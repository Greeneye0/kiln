// SPDX-License-Identifier: MIT
// PadRumble (since 0.2.0-dev.32.37, mod API 0.2.56; kiln#251): kiln.ui.input's rumble slots as public API. What rumble_play
// is handed (the owner, the controller with PadRumble.ActiveController as KILN_UI_PAD_ACTIVE, the strengths, the duration in
// whole milliseconds, the fade flag), refusals, Stop/StopAll, a mod's effects ending when it unloads, State, the player's
// setting (GameRumble), and a kiln.ui.input from before rumble (its v1 table is still taken for PadInput). Also the player's
// "Controller rumble" in kiln.json, handed to kiln.ui.input's set_game_rumble (Settings > Kiln's rows: SettingsPageTests). No game:
// a fake table.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.FakeUi;
using Xunit;

namespace Kiln.PadRumbleTests;

[Collection(UiSerial.Name)]
public sealed unsafe class PadRumbleTests : IDisposable
{
    private static readonly List<string> Calls = [];
    private static int _playResult, _stateResult;
    private static UiNative.RumbleState _state;
    private static uint _gameOn;
    private static float _gameStrength;
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly FakeUiTable.Backend _backend = new();
    private readonly UiNative.InputTable* _input;

    public PadRumbleTests()
    {
        FakeUiTable.Install();
        Backend.Current = _backend;
        lock (Calls) Calls.Clear();
        _playResult = 0;
        _stateResult = 0;
        _state = default;
        _gameOn = 0;
        _gameStrength = 1;
        UiNative.ResetForTests();
        PadRumble.ResetForTests();
        PlayerLook.ResetForTests();
        _input = (UiNative.InputTable*)NativeMemory.AllocZeroed((nuint)sizeof(UiNative.InputTable));
        _input->Header = new ServiceHeader { Size = UiNative.InputRumbleSize, Version = 1 };
        _input->PadStateFn = &PadStateOf;
        _input->RumblePlay = &Play;
        _input->RumbleStop = &Stop;
        _input->RumbleStopOwner = &StopOwner;
        _input->RumbleStateFn = &StateOf;
        _input->SetGameRumble = &SetGame;
        _input->GameRumble = &Game;
        UiNative.SetInputForTests(_input);
    }

    public void Dispose()
    {
        PlayerLook.ResetForTests();
        PadRumble.ResetForTests();
        UiNative.SetInputForTests(null);
        NativeMemory.Free(_input);
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PadStateOf(uint controller, UiNative.PadState* out_)
    {
        out_->Controller = controller;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Play(ulong owner, UiNative.Rumble* r, ulong* h)
    {
        lock (Calls) Calls.Add($"play owner {owner} size {r->Size} controller {r->Controller:x} low {r->Low} high {r->High} ms {r->DurationMs} flags {r->Flags}");
        if (_playResult != 0) return _playResult;
        *h = 900 + (ulong)Calls.Count;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Stop(ulong h)
    {
        lock (Calls) Calls.Add($"stop {h}");
        return h == 901 ? 0 : 2;  // NOT_FOUND for anything else
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint StopOwner(ulong owner)
    {
        lock (Calls) Calls.Add($"stop_owner {owner}");
        return 3;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StateOf(uint controller, UiNative.RumbleState* out_)
    {
        if (out_->Size < UiNative.RumbleStateV1Size) return 1;
        var legacy = _state;
        Buffer.MemoryCopy(&legacy, out_, out_->Size, UiNative.RumbleStateV1Size);
        out_->Size = UiNative.RumbleStateV1Size;
        out_->Controller = controller;
        return _stateResult;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetGame(uint on, float strength)
    {
        lock (Calls) Calls.Add($"set_game_rumble {on} {strength}");
        _gameOn = on;
        _gameStrength = strength;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Game(float* strength)
    {
        if (strength != null) *strength = _gameStrength;
        return _gameOn;
    }

    private static string[] Got()
    {
        lock (Calls) return [.. Calls];
    }

    [Fact]
    public void The_mirrors_are_kiln_ui_input_h_s_layout()
    {
        Assert.Equal(24, sizeof(UiNative.Rumble));
        Assert.Equal(16, (int)Marshal.OffsetOf<UiNative.Rumble>(nameof(UiNative.Rumble.DurationMs)));
        Assert.Equal(40, sizeof(UiNative.RumbleState));  // 0.2.0-dev.33.3 appended backend and slot (kiln#271)
        Assert.Equal(24, (int)Marshal.OffsetOf<UiNative.RumbleState>(nameof(UiNative.RumbleState.Sets)));
        Assert.Equal((int)UiNative.RumbleStateV1Size, (int)Marshal.OffsetOf<UiNative.RumbleState>(nameof(UiNative.RumbleState.Backend)));
        Assert.Equal((int)UiNative.InputTriggerGetSize, sizeof(UiNative.InputTable));
        Assert.Equal((int)UiNative.InputTriggerSize, (int)Marshal.OffsetOf<UiNative.InputTable>(nameof(UiNative.InputTable.TriggerGet)));
        Assert.Equal((int)UiNative.InputTouchSize, (int)Marshal.OffsetOf<UiNative.InputTable>(nameof(UiNative.InputTable.ShareTake)));
        Assert.Equal((int)UiNative.InputShareSize, (int)Marshal.OffsetOf<UiNative.InputTable>(nameof(UiNative.InputTable.TriggerPlay)));
        Assert.Equal((int)UiNative.InputRumbleSize, (int)Marshal.OffsetOf<UiNative.InputTable>(nameof(UiNative.InputTable.TouchStatusFn)));
        Assert.Equal((int)UiNative.InputV1Size, (int)Marshal.OffsetOf<UiNative.InputTable>(nameof(UiNative.InputTable.RumblePlay)));
        Assert.Equal(88, (int)Marshal.OffsetOf<UiNative.InputTable>(nameof(UiNative.InputTable.GameRumble)));
        Assert.Equal(0xFFFFFFFFu, UiNative.PadActive);
        Assert.Equal(-1, PadRumble.ActiveController);
    }

    [Fact]
    public void Play_hands_kiln_ui_input_the_effect()
    {
        Assert.True(PadRumble.Available);
        var a = PadRumble.Play(PadRumble.ActiveController, 0.8f, 0.3f, TimeSpan.FromMilliseconds(250), fade: true);
        var b = PadRumble.Play(2, 1.5f, -1f, TimeSpan.Zero);
        var c = PadRumble.Play(3, 0.5f, 0.5f, TimeSpan.FromTicks(4_000));  // 0.4 ms: one whole millisecond, never "until stopped"
        Assert.Equal([
            "play owner 0 size 24 controller ffffffff low 0.8 high 0.3 ms 250 flags 1",
            "play owner 0 size 24 controller 2 low 1.5 high -1 ms 0 flags 0",  // kiln.ui.input clamps the strengths
            "play owner 0 size 24 controller 3 low 0.5 high 0.5 ms 1 flags 0",
        ], Got());
        Assert.Equal((901UL, 902UL, 903UL), (a.Value, b.Value, c.Value));
        Assert.True(a.IsValid);
        Assert.False(default(RumbleHandle).IsValid);
        Assert.Equal(uint.MaxValue, PadRumble.Milliseconds(TimeSpan.FromDays(100)));
        Assert.Equal(2u, PadRumble.Milliseconds(TimeSpan.FromTicks(15_000)));
    }

    [Fact]
    public void Bad_arguments_throw_and_refusals_are_the_default_handle()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PadRumble.Play(4, 1, 1, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => PadRumble.Play(-2, 1, 1, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => PadRumble.Play(0, float.NaN, 1, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => PadRumble.Play(0, 1, float.NaN, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => PadRumble.Play(0, 1, 1, TimeSpan.FromMilliseconds(-1)));
        Assert.Throws<ArgumentException>(() => PadRumble.Play(0, 1, 1, TimeSpan.Zero, fade: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => PadRumble.State(4));
        Assert.Empty(Got());
        _playResult = 6;  // KILN_ERR_REVOKED: the mod is unloading
        Assert.Equal(default, PadRumble.Play(0, 1, 1, TimeSpan.FromSeconds(1)));
        _playResult = 3;  // UNAVAILABLE: no XInput library
        Assert.False(PadRumble.Play(0, 1, 1, TimeSpan.FromSeconds(1)).IsValid);
    }

    [Fact]
    public void Stop_StopAll_and_a_mods_effects_ending_when_it_unloads()
    {
        Assert.True(PadRumble.Stop(new RumbleHandle(901)));
        Assert.False(PadRumble.Stop(new RumbleHandle(77)));
        Assert.False(PadRumble.Stop(default));  // never asked
        Assert.Equal(3, PadRumble.StopAll());
        Assert.Equal(["stop 901", "stop 77", "stop_owner 0"], Got());
        lock (Calls) Calls.Clear();

        var mod = HostAccess.CreateContext(new ModInfo("thumper", "Thumper", "1.0.0", "."), 61, ".");
        var previous = HostAccess.Current;
        HostAccess.Current = mod;
        try
        {
            PadRumble.Play(1, 0.5f, 0.5f, TimeSpan.FromSeconds(1));
            PadRumble.Play(1, 0.5f, 0.5f, TimeSpan.FromSeconds(1));
            Assert.Equal(3, PadRumble.StopAll());
        }
        finally
        {
            HostAccess.Current = previous;
        }
        mod.Retire();
        var got = Got();
        Assert.StartsWith("play owner 61 ", got[0]);
        Assert.StartsWith("play owner 61 ", got[1]);
        Assert.Equal(["stop_owner 61", "stop_owner 61"], got[2..]);  // StopAll, then the unload: once, not once per effect
    }

    [Fact]
    public void Background_rumble_uses_the_collectible_callers_owner_and_stops_on_retirement()
    {
        var mod = HostAccess.CreateContext(new ModInfo("pad-worker", "Worker", "1.0", "."), 71, ".");
        var load = new System.Runtime.Loader.AssemblyLoadContext("pad-worker", isCollectible: true);
        try
        {
            var code = load.LoadFromAssemblyPath(typeof(PadWorker).Assembly.Location);
            ModContext.Remember(code, mod);
            var run = code.GetType(typeof(PadWorker).FullName!)!.GetMethod(nameof(PadWorker.PlayAndStop))!;
            Assert.Null(HostAccess.Current);
            Assert.True((bool)run.Invoke(null, null)!);
            mod.Retire();
            var got = Got();
            Assert.StartsWith("play owner 71 ", got[0]);
            Assert.StartsWith("play owner 71 ", got[2]);
            Assert.Equal("stop_owner 71", got[1]);
            Assert.Equal("stop_owner 71", got[3]);
            Assert.False((bool)run.Invoke(null, null)!);
            Assert.Equal(got, Got());
        }
        finally { mod.Retire(); load.Unload(); }
    }

    // The code that calls names the owner before the thread's flow does, as in 0.2.0-dev.33.23: a library mod's code on a worker
    // another mod started plays as the library, and StopAll (which always asked the calling code first) stops what it plays.
    [Fact]
    public void A_library_mods_code_on_another_mods_worker_plays_and_stops_as_the_library()
    {
        _backend.TickThreadId = Environment.CurrentManagedThreadId;  // the worker is off the tick, where the flow names a mod
        var app = HostAccess.CreateContext(new ModInfo("pad-app", "App", "1.0", "."), 77, ".");
        var library = HostAccess.CreateContext(new ModInfo("pad-library", "Library", "1.0", "."), 78, ".");
        var load = new System.Runtime.Loader.AssemblyLoadContext("pad-library", isCollectible: true);
        try
        {
            var code = load.LoadFromAssemblyPath(typeof(PadWorker).Assembly.Location);
            ModContext.Remember(code, library);
            var run = code.GetType(typeof(PadWorker).FullName!)!.GetMethod(nameof(PadWorker.PlayAndStop))!;
            var flow = ModAttribution.Enter(app);
            Task<bool> work;
            // a thread of its own: waiting for a pool task could run it here, on the tick
            try { work = Task.Factory.StartNew(() => (bool)run.Invoke(null, null)!, TaskCreationOptions.LongRunning); }
            finally { ModAttribution.Restore(flow); }
#pragma warning disable xUnit1031  // this class is unsafe: no await here
            Assert.True(work.GetAwaiter().GetResult());
#pragma warning restore xUnit1031
            var got = Got();
            Assert.StartsWith("play owner 78 ", got[0]);
            Assert.Equal("stop_owner 78", got[1]);
            Assert.StartsWith("play owner 78 ", got[2]);
        }
        finally { app.Retire(); library.Retire(); load.Unload(); }
    }

    // 0.2.0-dev.33.4: PlayTail and StopAllTail are only a call of the API, which an optimized build turns into a jump with no frame of
    // their own. Since 1.0 the API keeps that frame; under it is still the mod whose entry started the worker (ModAttribution). No
    // attribute on the fixture.
    [Fact]
    public void A_worker_started_in_a_mods_entry_plays_and_stops_for_that_mod_whatever_the_jit_did_to_its_frame()
    {
        var mod = HostAccess.CreateContext(new ModInfo("pad-tail", "Worker", "1.0", "."), 72, ".");
        var load = new System.Runtime.Loader.AssemblyLoadContext("pad-tail", isCollectible: true);
        try
        {
            var code = load.LoadFromAssemblyPath(typeof(PadWorker).Assembly.Location);
            ModContext.Remember(code, mod);
            var type = code.GetType(typeof(PadWorker).FullName!)!;
            var play = type.GetMethod(nameof(PadWorker.PlayTail))!;
            var stopAll = type.GetMethod(nameof(PadWorker.StopAllTail))!;
            var previous = HostAccess.Current;
            Task<(bool Played, int Stopped)> work;
            HostAccess.Current = mod;  // the host enters the mod's OnLoad, which starts its worker
            try { work = Task.Run(() => (((RumbleHandle)play.Invoke(null, null)!).IsValid, (int)stopAll.Invoke(null, null)!)); }
            finally { HostAccess.Current = previous; }
#pragma warning disable xUnit1031  // this class is unsafe: no await here
            var (played, stopped) = work.GetAwaiter().GetResult();
#pragma warning restore xUnit1031
            Assert.True(played);
            Assert.Equal(3, stopped);
            mod.Retire();
            var got = Got();
            Assert.StartsWith("play owner 72 ", got[0]);
            Assert.Equal(["stop_owner 72", "stop_owner 72"], got[1..]);  // StopAll's, then the unload's
        }
        finally { mod.Retire(); load.Unload(); }
    }

    [Fact]
    public void A_worker_from_a_nested_draw_callback_stops_only_the_drawing_mods_rumble()
    {
        var outer = HostAccess.CreateContext(new ModInfo("pad-outer", "Outer", "1.0", "."), 73, ".");
        var drawing = HostAccess.CreateContext(new ModInfo("pad-draw", "Draw", "1.0", "."), 74, ".");
        var previous = HostAccess.Current;
        Task<int>? stop = null;
        try
        {
            HostAccess.Current = outer;
            // The pool calls the API directly. No mod frame can identify the owner on the worker.
            Assert.True(UiModCalls.Invoke(drawing, _ => stop = Task.Run(PadRumble.StopAll), 0, "draw"));
            Assert.Same(outer, HostAccess.Current);
            Assert.Same(outer, ModAttribution.FlowedMod);
        }
        finally { HostAccess.Current = previous; }
#pragma warning disable xUnit1031  // this class is unsafe: no await here
        Assert.Equal(3, stop!.GetAwaiter().GetResult());
#pragma warning restore xUnit1031
        Assert.Equal(["stop_owner 74"], Got());
    }

    [Fact]
    public void State_reads_the_motors()
    {
        _state = new UiNative.RumbleState { Low = 0.75f, High = 0.25f, Effects = 2, LastResult = 1167, Sets = 40 };
        var got = PadRumble.State(1);
        Assert.Equal(new PadRumbleState(1, 0.75f, 0.25f, 2, 1167, 40), got);  // as in 0.2.0-dev.32.37: the motors only
        Assert.Equal(PadBackend.XInput, got.Backend);  // this fake has no touch slots: a Kiln before the DualSense backend
        Assert.Contains("XInput", got.Reason);
        _stateResult = 3;  // UNAVAILABLE: no XInput library, the record still filled
        _state = new UiNative.RumbleState { LastResult = uint.MaxValue };
        got = PadRumble.State(0);
        Assert.Equal(new PadRumbleState(0, 0, 0, 0, uint.MaxValue, 0), got);
        Assert.Equal(PadBackend.None, got.Backend);
        Assert.NotEmpty(got.Reason);
        Assert.False(PadRumble.Available);
    }

    [Fact]
    public void A_state_equals_another_by_its_six_motor_values_as_shipped()
    {
        // PadRumbleState shipped in 0.2.0-dev.32.37 with record equality over its six positional values; Backend and
        // Reason (0.2.0-dev.33.3) are read beside them and never change ==, Equals or GetHashCode.
        var shipped = new PadRumbleState(1, 0.5f, 0.25f, 2, 0, 7);
        var wired = shipped with { Backend = PadBackend.DualSenseUsb, Reason = "wired DualSense on USB" };
        Assert.True(shipped == wired);
        Assert.False(shipped != wired);
        Assert.True(shipped.Equals((object)wired));
        Assert.Equal(shipped.GetHashCode(), wired.GetHashCode());
        Assert.Equal(PadBackend.DualSenseUsb, wired.Backend);
        Assert.NotEqual(shipped, shipped with { Sets = 8 });
        Assert.NotEqual(shipped, shipped with { Low = 0.75f });
        Assert.Equal(new PadRumbleState(0, float.NaN, 0, 0, 0, 0), new PadRumbleState(0, float.NaN, 0, 0, 0, 0));
    }

    [Fact]
    public void An_older_kiln_ui_input_keeps_PadInput_and_has_no_rumble()
    {
        _input->Header.Size = UiNative.InputV1Size;  // 0.2.0-dev.31.13 .. 32.36: through pad_state
        Assert.True(PadInput.Available);
        Assert.False(UiNative.InputHasRumble);
        Assert.False(PadRumble.Available);
        Assert.False(PadRumble.GameRumble);
        Assert.Equal(default, PadRumble.Play(0, 1, 1, TimeSpan.FromSeconds(1)));
        Assert.False(PadRumble.Stop(new RumbleHandle(901)));
        Assert.Equal(0, PadRumble.StopAll());
        Assert.Equal(new PadRumbleState(2, 0, 0, 0, uint.MaxValue, 0), PadRumble.State(2));
        Assert.Equal(PadBackend.None, PadRumble.State(2).Backend);
        Assert.Empty(Got());
        // the lookup takes a v1-sized table (Services.Get would refuse it with the whole table's type)
        UiNative.SetInputForTests(null);
        FakeUiTable.Other["kiln.ui.input"] = (nint)_input;
        try
        {
            Assert.True(UiNative.Input == _input);
            Assert.False(UiNative.InputHasRumble);
            Assert.True(PadInput.Available);
        }
        finally
        {
            FakeUiTable.Other.Remove("kiln.ui.input");
        }
    }

    [Fact]
    public void GameRumble_is_the_players_setting_as_kiln_ui_input_has_it()
    {
        Assert.False(PadRumble.GameRumble);
        _gameOn = 1;
        _gameStrength = 1.5f;
        Assert.True(PadRumble.GameRumble);
        Assert.Equal(1.5f, PadRumble.GameRumbleStrength);
    }

    [Fact]
    public void The_players_rumble_setting_is_read_clamped_written_and_handed_to_kiln_ui_input()
    {
        Assert.Equal((false, 1f), (LookSettings.Default.Rumble, LookSettings.Default.RumbleStrength));  // off: as the game on PC
        var s = PlayerLook.Parse("{\"ui\": {\"rumble\": true, \"rumble_strength\": 7}}");
        Assert.Equal((true, 2f), (s.Rumble, s.RumbleStrength));
        Assert.Equal(0f, PlayerLook.Parse("{\"ui\": {\"rumble_strength\": -1}}").RumbleStrength);
        Assert.Equal(1f, new LookSettings("game", "", 0.55f, 1f, 1f, RumbleStrength: float.NaN).Clamped().RumbleStrength);
        Assert.Equal(0.75f, PlayerLook.Parse("{\"ui\": {\"rumble\": \"yes\", \"rumble_strength\": 0.75}}").RumbleStrength);
        Assert.False(PlayerLook.Parse("{\"ui\": {\"rumble\": \"yes\"}}").Rumble);
        // written only once it is not the default (or the file has it)
        Assert.DoesNotContain("rumble", PlayerLook.Splice("", LookSettings.Default));
        Assert.Equal(300, LookSettings.Default.RumbleQuietMs);
        Assert.Equal(50, PlayerLook.Parse("""{"ui":{"rumble_quiet_ms":1}}""").RumbleQuietMs);
        Assert.Equal(50, PlayerLook.Parse("""{"ui":{"rumble_quiet_ms":-5}}""").RumbleQuietMs);
        Assert.Equal(300, PlayerLook.Parse("""{"ui":{"rumble_quiet_ms":150.5}}""").RumbleQuietMs);
        Assert.Equal(300, PlayerLook.Parse("""{"ui":{"rumble_quiet_ms":9999999999999}}""").RumbleQuietMs);
        Assert.Equal(300, PlayerLook.Parse("""{"ui":{"rumble_quiet_ms":"oops"}}""").RumbleQuietMs);
        var on = LookSettings.Default with { Rumble = true, RumbleStrength = 0.5f, RumbleQuietMs = 175 };
        var text = PlayerLook.Splice("{\n  \"ui\": { \"look\": \"game\" }\n}\n", on);
        Assert.Contains("\"rumble\": true", text);
        Assert.Contains("\"rumble_strength\": 0.5", text);
        Assert.Contains("\"rumble_quiet_ms\": 175", text);
        Assert.Equal(on, PlayerLook.Parse(text));
        // returning to default updates an existing key in place
        Assert.Contains("\"rumble_quiet_ms\": 300", PlayerLook.Splice(text, on with { RumbleQuietMs = 300 }));
        Assert.Equal(1f, LookSettings.RumbleStepOf(1.1f));
        Assert.Equal(0.25f, LookSettings.RumbleStepOf(0f));
        Assert.Equal(2f, LookSettings.RumbleStepOf(9f));

        // handed to kiln.ui.input when it changes, and to Kiln.Audio (RumbleChanged)
        var heard = new List<(bool, float)>();
        void Hear(bool o, float st) => heard.Add((o, st));
        PlayerLook.RumbleChanged += Hear;
        try
        {
            PlayerLook.Use(on);
            PlayerLook.Use(on);  // unchanged: nothing told again
            PlayerLook.Use(on with { RumbleStrength = 2f });
            PlayerLook.Use(LookSettings.Default);
        }
        finally
        {
            PlayerLook.RumbleChanged -= Hear;
        }
        Assert.Equal(["set_game_rumble 1 0.5", "set_game_rumble 1 2", "set_game_rumble 0 1"], Got());
        Assert.Equal([(true, 0.5f), (true, 2f), (false, 1f)], heard);
        Assert.False(PadRumble.GameRumble);
    }

    [Fact]
    public void A_kiln_ui_input_without_rumble_is_not_told_the_setting()
    {
        _input->Header.Size = UiNative.InputV1Size;
        var heard = 0;
        void Hear(bool o, float st) => heard++;
        PlayerLook.RumbleChanged += Hear;
        try
        {
            PlayerLook.Use(LookSettings.Default with { Rumble = true });
        }
        finally
        {
            PlayerLook.RumbleChanged -= Hear;
        }
        Assert.Empty(Got());
        Assert.Equal(1, heard);  // Kiln.Audio still follows the setting (its effects go nowhere here)
        // a later apply with rumble there tells it
        _input->Header.Size = UiNative.InputRumbleSize;
        PlayerLook.Use(LookSettings.Default with { Rumble = true });
        Assert.Equal(["set_game_rumble 1 1"], Got());
    }
}

public static class PadWorker
{
    public static RumbleHandle PlayTail() => PadRumble.Play(0, 1f, 1f, TimeSpan.Zero);

    public static int StopAllTail() => PadRumble.StopAll();

    public static bool PlayAndStop()
    {
        if (!PadRumble.Play(0, 1f, 1f, TimeSpan.Zero).IsValid) return false;
        PadRumble.StopAll();
        return PadRumble.Play(0, 1f, 1f, TimeSpan.Zero).IsValid;
    }
}
