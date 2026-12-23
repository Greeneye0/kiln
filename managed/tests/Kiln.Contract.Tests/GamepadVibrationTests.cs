// SPDX-License-Identifier: MIT
// The game's vibration sounds (since 0.2.0-dev.32.37, mod API 0.2.56; kiln#251): kiln.audio's subscribe_vibration as
// Audio.OnGamepadVibration and Kiln's "Controller rumble" mapping (GameRumble). On a fake kiln.audio: one native subscription
// for every handler (there while one is), the record as the public event (the name's fallback, an unknown duration, a
// positional sound), handlers run as their mod with a throw logged once, a mod's handlers ending when it unloads, an older
// kiln.audio (v1 size) still taken; and the mapping's math (attenuation, clamps, the floor) into a fake kiln.ui.input.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class GamepadVibrationTests : FakeTableTest
{
    // The limits of the tests that hold a handler on another thread: it stays held for Held at most (a failed test never hangs
    // the run), and what must not wait for it has Through. On a slow machine that comes late; held up, it never comes.
    private static readonly TimeSpan Held = TimeSpan.FromSeconds(60), Through = TimeSpan.FromSeconds(30);

    private static readonly List<string> Calls = [];
    private static readonly object FlightGate = new();
    private static delegate* unmanaged[Cdecl]<AudioNative.Vibration*, void*, void> _fn;
    private static void* _user;
    private static ulong _nextHandle = 31;
    private static ulong _activeHandle;
    private static int _inFlight;
    private static bool _waitInFlight;
    private static int _unsubActive;
    private static int _maxConcurrentUnsubs;
    private static readonly AsyncLocal<string?> Flow = new();  // stands for what flows with a mod's code (ModAttribution)
    private static string? _unsubFlow;
    private static int _subscribeResult;
    private static int _playResult;
    private readonly AudioNative.Table* _audio;
    private UiNative.InputTable* _input;

    public GamepadVibrationTests()
    {
        lock (Calls) Calls.Clear();
        _fn = null;
        _user = null;
        _nextHandle = 31;
        _activeHandle = 0;
        _inFlight = 0;
        _waitInFlight = false;
        _unsubActive = 0;
        _maxConcurrentUnsubs = 0;
        _subscribeResult = 0;
        _playResult = 0;
        PlayerLook.ResetForTests();
        GameRumble.ResetForTests();
        GamepadVibrations.ResetForTests();
        _audio = Alloc<AudioNative.Table>();
        _audio->Header = new ServiceHeader { Size = (uint)sizeof(AudioNative.Table), Version = 1 };
        _audio->SubscribeVibration = &Subscribe;
        _audio->UnsubscribeVibration = &Unsubscribe;
        AudioNative.SetForTests(_audio);
    }

    public override void Dispose()
    {
        GameRumble.ResetForTests();
        GamepadVibrations.ResetForTests();
        PlayerLook.ResetForTests();
        AudioNative.SetForTests(null);
        if (_input != null)
        {
            UiNative.SetInputForTests(null);
            NativeMemory.Free(_input);
        }
        base.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(ulong owner, delegate* unmanaged[Cdecl]<AudioNative.Vibration*, void*, void> fn, void* user, ulong* h)
    {
        if (fn == null && h == null)
        {
            lock (Calls) Calls.Add("ask");  // only asks: nothing subscribed, nothing hooked
            return _subscribeResult;
        }
        lock (Calls) Calls.Add($"subscribe owner {owner}");
        if (_subscribeResult != 0) return _subscribeResult;
        var handle = _nextHandle++;
        lock (FlightGate)
        {
            _fn = fn;
            _user = user;
            _activeHandle = handle;
        }
        *h = handle;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unsubscribe(ulong h)
    {
        var concurrent = Interlocked.Increment(ref _unsubActive);
        int seen;
        do { seen = Volatile.Read(ref _maxConcurrentUnsubs); }
        while (concurrent > seen && Interlocked.CompareExchange(ref _maxConcurrentUnsubs, concurrent, seen) != seen);
        try
        {
            lock (FlightGate)
            {
                if (_waitInFlight)
                {
                    var deadline = Environment.TickCount64 + (long)Held.TotalMilliseconds;
                    while (_inFlight > 0)
                    {
                        var left = (int)(deadline - Environment.TickCount64);
                        if (left <= 0) break;
                        Monitor.Wait(FlightGate, left);
                    }
                }
                if (_activeHandle == h)
                {
                    _fn = null;
                    _user = null;
                    _activeHandle = 0;
                }
            }
            _unsubFlow = Flow.Value;
            lock (Calls) Calls.Add($"unsubscribe {h}");
            return 0;
        }
        finally
        {
            Interlocked.Decrement(ref _unsubActive);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Play(ulong owner, UiNative.Rumble* r, ulong* h)
    {
        if (_playResult != 0)
        {
            *h = 0;
            return _playResult;
        }
        lock (Calls) Calls.Add(FormattableString.Invariant($"rumble owner {owner} controller {r->Controller:x} low {r->Low:0.###} high {r->High:0.###} ms {r->DurationMs} flags {r->Flags}"));
        *h = 5;
        return 0;
    }

    private static string[] Got()
    {
        lock (Calls) return [.. Calls];
    }

    private static readonly Guid Hit = new("5b4a3c2d-1e0f-4a1b-9c8d-7e6f5a4b3c2d");

    /// <summary>kiln.audio reports one vibration sound, as audio.cpp does.</summary>
    private static void Send(float intensity = 1, string name = "", long durationNs = 0, bool positional = false, WorldPosition at = default,
        float min = 0, float max = 0, bool extra = false, WorldPosition? listener = null, uint container = 0, Guid? clip = null)
    {
        delegate* unmanaged[Cdecl]<AudioNative.Vibration*, void*, void> fn;
        void* user;
        lock (FlightGate)
        {
            fn = _fn;
            user = _user;
            Assert.True(fn != null, "no vibration subscription");
            _inFlight++;
        }
        try
        {
            var v = new AudioNative.Vibration
            {
                Size = (uint)sizeof(AudioNative.Vibration), Intensity = intensity, MinDistance = min, MaxDistance = max, DurationNs = durationNs,
                Position = new AudioNative.Vec3(at), Listener = new AudioNative.Vec3(listener ?? default),
                Flags = (positional ? AudioNative.VibrationPositional : 0) | (extra ? AudioNative.VibrationExtraRumble : 0) |
                        (durationNs > 0 ? AudioNative.VibrationDuration : 0) | (listener is null ? 0 : AudioNative.VibrationListener),
            };
            v.Reserved0 = container;
            AudioNative.WriteGuid(clip ?? Hit, v.Sound);
            var bytes = Encoding.UTF8.GetBytes(name);
            for (var i = 0; i < bytes.Length && i < 63; i++) v.Name[i] = bytes[i];
            fn(&v, user);
        }
        finally
        {
            lock (FlightGate)
            {
                _inFlight--;
                if (_inFlight == 0) Monitor.PulseAll(FlightGate);
            }
        }
    }

    [Fact]
    public void The_mirror_is_kiln_audio_h_s_layout()
    {
        Assert.Equal(160, sizeof(AudioNative.Vibration));
        Assert.Equal(136, (int)Marshal.OffsetOf<AudioNative.Vibration>(nameof(AudioNative.Vibration.Listener)));
        Assert.Equal(24, (int)Marshal.OffsetOf<AudioNative.Vibration>(nameof(AudioNative.Vibration.Intensity)));
        Assert.Equal(36, (int)Marshal.OffsetOf<AudioNative.Vibration>(nameof(AudioNative.Vibration.Reserved0)));
        Assert.Equal(40, (int)Marshal.OffsetOf<AudioNative.Vibration>(nameof(AudioNative.Vibration.DurationNs)));
        Assert.Equal(48, (int)Marshal.OffsetOf<AudioNative.Vibration>(nameof(AudioNative.Vibration.Position)));
        Assert.Equal(72, (int)Marshal.OffsetOf<AudioNative.Vibration>(nameof(AudioNative.Vibration.Name)));
        Assert.Equal((int)AudioNative.VibrationSize, (int)Marshal.OffsetOf<AudioNative.Table>(nameof(AudioNative.Table.Volume)));  // the volume read is appended after (since 1.0)
        Assert.Equal((int)AudioNative.V1Size, (int)Marshal.OffsetOf<AudioNative.Table>(nameof(AudioNative.Table.SubscribeVibration)));
    }

    [Fact]
    public void One_subscription_serves_every_handler_while_one_is_there()
    {
        Assert.Empty(Got());  // nobody listens: kiln.audio is not asked (it hooks the game only while someone listens)
        var a = new List<GamepadVibrationEvent>();
        var b = new List<GamepadVibrationEvent>();
        var ha = Audio.OnGamepadVibration(a.Add);
        var hb = Audio.OnGamepadVibration(b.Add);
        Assert.Equal(["subscribe owner 0"], Got());  // one, under Kiln's own owner
        Send();
        Assert.Single(a);
        Assert.Single(b);
        ha.Dispose();
        Send();
        Assert.Single(a);
        Assert.Equal(2, b.Count);
        hb.Dispose();
        hb.Dispose();  // twice: nothing more
        Assert.True(GamepadVibrations.WaitUnsubscribeIdleForTests());
        Assert.Equal(["subscribe owner 0", "unsubscribe 31"], Got());
        Assert.False(GamepadVibrations.Subscribed);
        Assert.Throws<ArgumentNullException>(() => Audio.OnGamepadVibration(null!));
    }

    [Fact]
    public void The_record_becomes_the_event()
    {
        var got = new List<GamepadVibrationEvent>();
        using var h = Audio.OnGamepadVibration(got.Add);
        Send(intensity: 2.5f, name: "sfx_hit_heavy_01", durationNs: 350_000_000, positional: true, at: new WorldPosition(10, 2, -4), min: 3, max: 30,
            listener: new WorldPosition(7, 2, -4));
        Send(extra: true);  // no name and no length: the clip was not loaded; no listener (the menu)
        Assert.Equal(new GamepadVibrationEvent(Hit, "sfx_hit_heavy_01", 2.5f, TimeSpan.FromMilliseconds(350), true, new WorldPosition(10, 2, -4), 3, 30,
            false, PadRumble.ActiveController, new WorldPosition(7, 2, -4)), got[0]);
        Assert.Equal(new GamepadVibrationEvent(Hit, Hit.ToString(), 1, TimeSpan.Zero, false, default, 0, 0, true, -1, null), got[1]);
    }

    [Fact]
    public void A_late_subscription_adds_no_handler_and_a_live_mods_own_thread_is_that_mods()
    {
        // Kiln 1.0's late calls: a gone mod's thread, timer or await subscribes nothing, where its handler was kept as Kiln's
        var gone = HostAccess.CreateContext(new ModInfo("late.rumble", "late.rumble", "1.0.0", "."), 63, ".");
        TestKit.LateCalls.LateCall(gone, () => Audio.OnGamepadVibration(_ => { }).Dispose(), () => (GamepadVibrations.Count, Got().Length));
        TestKit.LateCalls.LateCall(gone, () => Audio.OnGamepadVibration(_ => { }), () => (GamepadVibrations.Count, Got().Length));

        var live = HostAccess.CreateContext(new ModInfo("live.rumble", "live.rumble", "1.0.0", "."), 64, ".");
        HostAccess.Current = null;
        var backend = (OfflineBackend)Kiln.Backend.Current;
        backend.TickThread = false;  // the mod's own thread is not the tick thread
        var flow = ModAttribution.Enter(live);
        var thread = new Thread(() => Audio.OnGamepadVibration(_ => { }));
        thread.Start();
        ModAttribution.Restore(flow);
        thread.Join();
        backend.TickThread = true;
        Assert.Equal(1, GamepadVibrations.Count);
        live.Retire();
        Assert.Equal(0, GamepadVibrations.Count);  // its unload takes it out
    }

    [Fact]
    public void A_handler_runs_as_its_mod_logs_its_first_throw_and_ends_with_the_mod()
    {
        var other = HostAccess.CreateContext(new ModInfo("thumper", "Thumper", "1.0.0", "."), 62, ".");
        HostAccess.Current = other;
        ModContext? seen = null;
        var throws = 0;
        Audio.OnGamepadVibration(_ => { seen = ModContext.CurrentMod; throws++; throw new InvalidOperationException("boom"); });
        HostAccess.Current = Mod;
        var calls = 0;
        using var mine = Audio.OnGamepadVibration(_ => calls++);
        HostAccess.Current = null;
        Send();
        Send();
        Assert.Same(other, seen);
        Assert.Equal((2, 2), (throws, calls));  // the throwing handler stays, the next one still runs
        lock (Backend.Lines) Assert.Single(Backend.Lines, l => l.Contains("boom", StringComparison.Ordinal));
        other.Retire();
        Send();
        Assert.Equal((2, 3), (throws, calls));
        Assert.Equal(1, GamepadVibrations.Count);
    }

    [Fact]
    public void A_handler_added_on_a_mods_own_thread_ends_with_that_mod()
    {
        var other = HostAccess.CreateContext(new ModInfo("worker", "Worker", "1.0.0", "."), 63, ".");
        var ran = new List<string?>();
        HostAccess.Current = null;  // a thread of the mod's own: no callback of it is running here
        var backend = (OfflineBackend)Kiln.Backend.Current;
        backend.TickThread = false;
        var outer = ModAttribution.Enter(other);
        try
        {
            Audio.OnGamepadVibration(_ => ran.Add(ModContext.CurrentMod?.Info.Id));
        }
        finally
        {
            ModAttribution.Restore(outer);
            backend.TickThread = true;
        }
        Send();
        Assert.Equal(["worker"], ran);
        other.Retire();
        Send();
        Assert.Equal(["worker"], ran);
        Assert.Equal(0, GamepadVibrations.Count);
    }

    [Fact]
    public void Availability_follows_kiln_audio()
    {
        Assert.True(Audio.GamepadVibrationAvailable);  // asked once, without subscribing (no hook made just to ask)
        Assert.Equal(["ask"], Got());
        Assert.True(Audio.GamepadVibrationAvailable);
        Assert.Single(Got());
        Assert.False(GamepadVibrations.Subscribed);

        GamepadVibrations.ResetForTests();
        _subscribeResult = AudioNative.Unavailable;  // this build's vibration site was not found
        Assert.False(Audio.GamepadVibrationAvailable);
        using var h = Audio.OnGamepadVibration(_ => { });  // taken, never called
        Assert.False(GamepadVibrations.Subscribed);

        // an older kiln.audio (through status_json): taken for sounds, no vibration report
        _audio->Header.Size = AudioNative.V1Size;
        Assert.False(AudioNative.HasVibration);
        Assert.False(Audio.GamepadVibrationAvailable);
        AudioNative.SetForTests(null);
        Backend.Tables["kiln.audio"] = (nint)_audio;
        Assert.True(AudioNative.T == _audio);
        Assert.False(AudioNative.HasVibration);
    }

    // ---- Kiln's "Controller rumble" ----

    private static GamepadVibrationEvent Event(float intensity = 1, TimeSpan duration = default, bool positional = false, WorldPosition at = default,
        float min = 0, float max = 0) => new(Hit, "hit", intensity, duration, positional, at, min, max, false, PadRumble.ActiveController, null);

    [Fact]
    public void The_mapping_math()
    {
        // strength and the motors' shares
        Assert.Equal((0.6f, 0.35f, TimeSpan.FromMilliseconds(200)), GameRumble.Map(Event(), 1, null)!.Value);
        var half = GameRumble.Map(Event(duration: TimeSpan.FromMilliseconds(300)), 0.5f, null)!.Value;
        Assert.Equal((0.3f, 0.175f, TimeSpan.FromMilliseconds(250)), (half.Low, half.High, half.Duration));
        // clamped to 0..1, the durations to 150..250 ms
        Assert.Equal((1f, 1f, TimeSpan.FromMilliseconds(250)), GameRumble.Map(Event(10, TimeSpan.FromSeconds(4)), 2, null)!.Value);
        Assert.Equal(TimeSpan.FromMilliseconds(150), GameRumble.Map(Event(duration: TimeSpan.FromMilliseconds(10)), 1, null)!.Value.Duration);
        // too weak to feel, or off
        Assert.Null(GameRumble.Map(Event(0.03f), 1, null));          // 0.018 and 0.0105: both under 0.02
        Assert.NotNull(GameRumble.Map(Event(0.04f), 1, null));       // 0.024 low
        Assert.Null(GameRumble.Map(Event(), 0, null));
        Assert.Null(GameRumble.Map(Event(float.NaN), 1, null));
        // a positional sound: full inside its min distance, linear to 0 at its max distance; 1 with no listener
        var at = new WorldPosition(0, 0, 0);
        Assert.Equal(1f, GameRumble.Attenuation(Event(positional: true, at: new WorldPosition(2, 0, 0), min: 3, max: 13), at));
        Assert.Equal(0.5f, GameRumble.Attenuation(Event(positional: true, at: new WorldPosition(8, 0, 0), min: 3, max: 13), at), 5);
        Assert.Equal(0f, GameRumble.Attenuation(Event(positional: true, at: new WorldPosition(20, 0, 0), min: 3, max: 13), at));
        Assert.Equal(1f, GameRumble.Attenuation(Event(positional: true, at: new WorldPosition(20, 0, 0), min: 3, max: 13), null));
        Assert.Equal(1f, GameRumble.Attenuation(Event(at: new WorldPosition(20, 0, 0), min: 3, max: 13), at));  // not positional
        Assert.Equal(0f, GameRumble.Attenuation(Event(positional: true, at: new WorldPosition(5, 0, 0), min: 3, max: 3), at));  // no range
        Assert.Null(GameRumble.Map(Event(positional: true, at: new WorldPosition(20, 0, 0), min: 3, max: 13), 1, at));
    }

    private void InstallPad()
    {
        _input = (UiNative.InputTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.InputTable));
        _input->Header = new ServiceHeader { Size = UiNative.InputRumbleSize, Version = 1 };
        _input->RumblePlay = &Play;
        _input->RumbleStop = &Stop;
        _input->RumbleStopOwner = &StopOwner;
        _input->RumbleStateFn = &State;
        _input->SetGameRumble = &SetGame;
        _input->GameRumble = &Game;
        UiNative.SetInputForTests(_input);
    }

    private sealed class Clock : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public long Ticks;
        public override long GetTimestamp() => Ticks;
    }

    [Fact]
    public void Repeating_containers_play_once_each_until_quiet()
    {
        InstallPad();
        var clock = new Clock();
        GameRumble.Follow(true, 1, clock);
        var other = new Guid("c9499b1a-8458-4c48-be34-136bb1d26efb");
        var heard = 0;
        using var raw = Audio.OnGamepadVibration(_ => heard++);
        for (int i = 0; i < 800; ++i)
        {
            // Five requests per one from the second container. The first alternates clips,
            // one of them shared with the second. Clip identity would get both cases wrong.
            clock.Ticks = i * TimeSpan.TicksPerSecond / 800;
            Send(4.503f, container: 11, clip: i % 2 == 0 ? Hit : other);
            if (i % 5 == 0) Send(0.92f, container: 22);
        }
        Assert.Equal(960, heard);
        Assert.Equal(2, Got().Count(x => x.StartsWith("rumble ")));
        Assert.Contains("rumble owner 0 controller ffffffff low 1 high 1 ms 200 flags 1", Got());
        Assert.Contains("rumble owner 0 controller ffffffff low 0.552 high 0.322 ms 200 flags 1", Got());
        // Only the second container has been quiet for 300 ms. The rejected first renews its own window.
        clock.Ticks += 299 * TimeSpan.TicksPerMillisecond;
        Send(container: 11);
        Send(container: 22);
        Assert.Equal(3, Got().Count(x => x.StartsWith("rumble ")));
        // 100 ms after the rejected repeat (399 ms after the burst ended), container 11 is still inside its renewed quiet window.
        clock.Ticks += 100 * TimeSpan.TicksPerMillisecond;
        Send(container: 11);
        Assert.Equal(3, Got().Count(x => x.StartsWith("rumble ")));
        clock.Ticks += 300 * TimeSpan.TicksPerMillisecond;
        Send(container: 11);
        Send(container: 22);
        Assert.Equal(5, Got().Count(x => x.StartsWith("rumble ")));
        lock (Backend.Lines) Assert.Equal(5, Backend.Lines.Count(l => l.Contains("rumble pulse", StringComparison.Ordinal)));
    }

    [Fact]
    public void Silent_or_out_of_range_requests_do_not_suppress_a_real_pulse()
    {
        InstallPad();
        var clock = new Clock();
        GameRumble.Follow(true, 1, clock);
        var listener = new WorldPosition(0, 0, 0);

        // Out-of-range positional event maps to null: must not poison the container's repeat window.
        Send(intensity: 1, positional: true, at: new WorldPosition(20, 0, 0), min: 3, max: 13, listener: listener, container: 31);
        clock.Ticks += 100 * TimeSpan.TicksPerMillisecond;
        Send(intensity: 1, positional: true, at: new WorldPosition(1, 0, 0), min: 3, max: 13, listener: listener, container: 31);
        Assert.Equal(1, Got().Count(x => x.StartsWith("rumble ")));

        // Below-floor request must not suppress a strong request from the same container right after.
        Send(intensity: 0.01f, container: 32);
        clock.Ticks += 50 * TimeSpan.TicksPerMillisecond;
        Send(intensity: 1f, container: 32);
        Assert.Equal(2, Got().Count(x => x.StartsWith("rumble ")));

        // Zero player strength produces no pulse and must not suppress once strength is raised.
        GameRumble.Follow(true, 0f, clock);
        Send(intensity: 1f, container: 33);
        GameRumble.Follow(true, 1f, clock);
        clock.Ticks += 50 * TimeSpan.TicksPerMillisecond;
        Send(intensity: 1f, container: 33);
        Assert.Equal(3, Got().Count(x => x.StartsWith("rumble ")));
    }

    [Fact]
    public void Debug_log_uses_invariant_decimals_and_skips_suppressed_or_failed_pulses()
    {
        InstallPad();
        var clock = new Clock();
        GameRumble.Follow(true, 1, clock);
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Send(intensity: 4.503f, container: 41);
            Send(intensity: 4.503f, container: 41); // suppressed repeat: no second log line
            _playResult = 3; // unavailable: invalid handle, no debug log line
            Send(intensity: 1f, container: 42);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
        lock (Backend.Lines)
        {
            var line = Assert.Single(Backend.Lines, l => l.Contains("rumble pulse", StringComparison.Ordinal));
            Assert.StartsWith("Debug: audio: ", line, StringComparison.Ordinal);
            Assert.Contains("4.503", line, StringComparison.Ordinal);
            Assert.DoesNotContain("4,503", line, StringComparison.Ordinal);
            Assert.Contains("low 1, high 1", line, StringComparison.Ordinal);
            Assert.Contains("200 ms", line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Stale_repeat_history_entries_are_pruned_without_forgetting_active_bursts()
    {
        InstallPad();
        var clock = new Clock();
        GameRumble.Follow(true, 1, clock);

        for (uint i = 1; i <= GameRumble.PruneThreshold; i++) Send(container: i);
        Assert.Equal(GameRumble.PruneThreshold, GameRumble.TrackedKeysForTests);

        // Keep one recent container active inside the stale window, then trigger pruning past 1,000 ms.
        clock.Ticks = 900 * TimeSpan.TicksPerMillisecond;
        Send(container: 10_000);
        clock.Ticks = 1_000 * TimeSpan.TicksPerMillisecond;
        Send(container: 10_001);
        Assert.Equal(2, GameRumble.TrackedKeysForTests);

        // The active container (last seen 150 ms ago) is still suppressed after stale pruning.
        var countBefore = Got().Count(x => x.StartsWith("rumble "));
        clock.Ticks = 1_050 * TimeSpan.TicksPerMillisecond;
        Send(container: 10_000);
        Assert.Equal(countBefore, Got().Count(x => x.StartsWith("rumble ")));
    }

    [Fact]
    public void The_live_delay_older_hosts_and_reenabling_rumble()
    {
        InstallPad();
        var clock = new Clock();
        var previous = PlayerLook.Current;
        try
        {
            GameRumble.Follow(true, 1, clock);
            Send();
            Send();
            Send(clip: new Guid("c9499b1a-8458-4c48-be34-136bb1d26efb"));
            Assert.Equal(2, Got().Count(x => x.StartsWith("rumble ")));
            PlayerLook.Use(previous with { Rumble = true, RumbleQuietMs = 50 });
            clock.Ticks += 49 * TimeSpan.TicksPerMillisecond;
            Send();
            Assert.Equal(2, Got().Count(x => x.StartsWith("rumble ")));
            clock.Ticks += 50 * TimeSpan.TicksPerMillisecond;
            Send();
            Assert.Equal(3, Got().Count(x => x.StartsWith("rumble ")));
            GameRumble.Follow(false, 1);
            GameRumble.Follow(true, 1, clock);
            Send();
            Assert.Equal(4, Got().Count(x => x.StartsWith("rumble ")));
        }
        finally { PlayerLook.Use(previous); }
    }

    [Fact]
    public void The_setting_on_turns_the_games_vibration_sounds_into_rumble()
    {
        InstallPad();

        GameRumble.Follow(false, 1);
        Assert.Empty(Got());  // off: Kiln does not listen
        GameRumble.Follow(true, 1.5f);
        Assert.True(GameRumble.Following);
        Assert.Equal(["subscribe owner 0"], Got());
        Send(intensity: 1, durationNs: 250_000_000);
        Send(intensity: 0.01f, container: 4);  // too weak: nothing (distinct container so floor filter runs)
        // a positional sound half way between its distances from the event's listener (on any thread: no tick read)
        Send(intensity: 1, durationNs: 250_000_000, positional: true, at: new WorldPosition(8, 0, 0), min: 3, max: 13, listener: new WorldPosition(0, 0, 0), container: 1);
        Send(intensity: 1, positional: true, at: new WorldPosition(20, 0, 0), min: 3, max: 13, listener: new WorldPosition(0, 0, 0), container: 2);  // out of range
        Send(intensity: 1, positional: true, at: new WorldPosition(20, 0, 0), min: 3, max: 13, container: 3);  // no listener: full
        Assert.Equal(["subscribe owner 0", "rumble owner 0 controller ffffffff low 0.9 high 0.525 ms 250 flags 1",
            "rumble owner 0 controller ffffffff low 0.45 high 0.263 ms 250 flags 1",
            "rumble owner 0 controller ffffffff low 0.9 high 0.525 ms 200 flags 1"], Got());
        GameRumble.Follow(false, 1.5f);
        Assert.False(GameRumble.Following);
        Assert.True(GamepadVibrations.WaitUnsubscribeIdleForTests());
        Assert.Equal("unsubscribe 31", Got()[^1]);
    }

    [Fact]
    public void The_unsubscribe_worker_does_not_run_as_the_mod_whose_Dispose_started_it()
    {
        var handler = Audio.OnGamepadVibration(_ => { });
        _unsubFlow = "not called";
        Flow.Value = "a mod";
        try { handler.Dispose(); }
        finally { Flow.Value = null; }
        Assert.True(GamepadVibrations.WaitUnsubscribeIdleForTests());
        Assert.Null(_unsubFlow);
        Assert.Equal("unsubscribe 31", Got()[^1]);
    }

    [Fact]
    public void A_blocking_vibration_handler_does_not_block_Dispose_Retire_or_other_subscribers()
    {
        _waitInFlight = true;
        var modA = HostAccess.CreateContext(new ModInfo("hang.vib", "hang.vib", "1.0.0", "."), 70, ".");
        var modB = HostAccess.CreateContext(new ModInfo("other.vib", "other.vib", "1.0.0", "."), 71, ".");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        IDisposable? subA = null;
        IDisposable? subB = null;
        try
        {
            HostAccess.Current = modA;
            subA = Audio.OnGamepadVibration(_ =>
            {
                entered.Set();
                if (!release.Wait(Held)) throw new TimeoutException("test did not release vibration handler");
            });
            HostAccess.Current = null;

            Exception? sendError = null;
            var soundThread = new Thread(() =>
            {
                try { Send(); }
                catch (Exception ex) { sendError = ex; }
            });
            soundThread.Start();
            try
            {
                Assert.True(entered.Wait(Through), "sound thread did not enter vibration handler");
                var bCalls = 0;
                var tickDone = Task.Run(() =>
                {
                    // Disposing the last handler while a sound-thread callback is stuck must not block the tick thread.
                    subA.Dispose();
                    modA.Retire();
                    HostAccess.Current = modB;
                    try { subB = Audio.OnGamepadVibration(_ => Interlocked.Increment(ref bCalls)); }
                    finally { HostAccess.Current = null; }
                });
                Assert.True(tickDone.Wait(Through),
                    "GamepadVibrations.Sync blocked the caller waiting on native UnsubscribeVibration");
                Assert.True(GamepadVibrations.Subscribed);
                // Delivering a sound now reaches mod B, not the retired/disposed mod A.
                Send();
                Assert.Equal(1, bCalls);
            }
            finally
            {
                release.Set();
                Assert.True(soundThread.Join(Through));
            }
            Assert.Null(sendError);
            subB?.Dispose();
            Assert.True(GamepadVibrations.WaitUnsubscribeIdleForTests());
            Assert.Contains("unsubscribe 31", Got());
            Assert.Contains("unsubscribe 32", Got());
            Assert.Equal(1, Volatile.Read(ref _maxConcurrentUnsubs));
        }
        finally
        {
            subB?.Dispose();
            modA.Retire();
            modB.Retire();
            HostAccess.Current = null;
        }
    }

    [Fact]
    public void Retiring_a_mod_with_a_blocked_vibration_handler_does_not_block_Retire()
    {
        _waitInFlight = true;
        var modA = HostAccess.CreateContext(new ModInfo("hang.retire", "hang.retire", "1.0.0", "."), 72, ".");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            HostAccess.Current = modA;
            Audio.OnGamepadVibration(_ =>
            {
                entered.Set();
                if (!release.Wait(Held)) throw new TimeoutException("test did not release vibration handler");
            });
            HostAccess.Current = null;

            Exception? sendError = null;
            var soundThread = new Thread(() =>
            {
                try { Send(); }
                catch (Exception ex) { sendError = ex; }
            });
            soundThread.Start();
            try
            {
                Assert.True(entered.Wait(Through));
                var retireDone = Task.Run(() => modA.Retire());
                Assert.True(retireDone.Wait(Through),
                    "ModContext.Retire blocked in GamepadVibrations waiting on native UnsubscribeVibration");
                Assert.Equal(0, GamepadVibrations.Count);
            }
            finally
            {
                release.Set();
                Assert.True(soundThread.Join(Through));
            }
            Assert.Null(sendError);
            Assert.True(GamepadVibrations.WaitUnsubscribeIdleForTests());
            Assert.Contains("unsubscribe 31", Got());
        }
        finally
        {
            modA.Retire();
            HostAccess.Current = null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Stop(ulong h) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint StopOwner(ulong owner) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int State(uint controller, UiNative.RumbleState* s) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetGame(uint on, float strength) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Game(float* strength) => 0;
}
