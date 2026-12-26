// SPDX-License-Identifier: MIT
// A game hosting its world: one kiln.log line when the hosted server world stops stepping (the pause menu of a world hosted
// offline) and one when it steps again (since 0.2.0-dev.32.17; Ugano27's report could not tell the two apart).
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln.Host;
using Xunit;
using Assert = Xunit.Assert;

namespace Kiln.Host.Tests;

public sealed class HostedPauseTests
{
    private const string Paused = "lifecycle: hosted world paused at step ";

    [Fact]
    public void One_line_when_the_hosted_world_stops_and_one_when_it_steps_again()
    {
        var lines = new List<string>();
        var p = new HostedPause();
        p.Frame(5_000, lines.Add);           // no step yet (the world is loading): nothing to say
        p.Stepped(1, 10_000, lines.Add);
        p.Frame(10_999, lines.Add);          // a hitch under a second is no pause
        Assert.Empty(lines);
        p.Frame(11_000, lines.Add);
        p.Frame(11_016, lines.Add);
        p.Frame(60_000, lines.Add);          // every UI frame while paused: still the one line
        Assert.Equal([Paused + "1 (no step for 1000 ms; the pause menu of a world hosted offline stops it)"], lines);
        Assert.True(p.Paused);
        p.Stepped(2, 72_500, lines.Add);
        p.Stepped(3, 72_516, lines.Add);
        Assert.Equal(["lifecycle: hosted world resumed at step 2 after 62.5 s"], lines.Skip(1));
        Assert.False(p.Paused);
        // paused again: one more pair
        p.Frame(73_400, lines.Add);
        p.Frame(73_516, lines.Add);
        p.Frame(73_532, lines.Add);
        p.Stepped(4, 79_016, lines.Add);
        Assert.Equal(4, lines.Count);
        Assert.StartsWith(Paused + "3 ", lines[2], StringComparison.Ordinal);
        Assert.Equal("lifecycle: hosted world resumed at step 4 after 6.5 s", lines[3]);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint HostedWorld(uint kind) => kind == KilnAbi.WorldServer ? (nuint)1 : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint RemoteWorld(uint kind) => kind == KilnAbi.WorldClient ? (nuint)1 : 0;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public unsafe void The_real_UI_hook_observes_only_a_hosted_world_without_driving_services(bool hosting)
    {
        var lines = new List<string>();
        var p = new HostedPause();
        p.Stepped(123, Environment.TickCount64 - HostedPause.PausedMs - 100, lines.Add);
        var api = new KilnApi { World = hosting ? &HostedWorld : &RemoteWorld };
        // Exercise UiTick's actual early-return path. Leaving the mod/service fields uninitialized also proves it does
        // not run their tick while either world exists. No native host, files, sleeping or live world is needed.
        var host = (HostRuntime)RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(HostRuntime).GetField("_api", fields)!.SetValue(host, Pointer.Box(&api, typeof(KilnApi*)));
        typeof(HostRuntime).GetField("_hostedPause", fields)!.SetValue(host, p);
        typeof(HostRuntime).GetField("_infoLine", fields)!.SetValue(host, (Action<string>)lines.Add);
        host.UiTick(1);
        host.UiTick(2);
        Assert.Equal(hosting, p.Paused);
        if (hosting) Assert.Single(lines);
        else Assert.Empty(lines);
    }

    [Fact]
    public void Concurrent_frames_and_steps_never_log_an_unpaired_transition()
    {
        for (var i = 0; i < 10_000; i++)
        {
            var p = new HostedPause();
            var lines = new ConcurrentQueue<string>();
            p.Stepped(1, 10_000, lines.Enqueue);
            Parallel.Invoke(() => p.Frame(20_000, lines.Enqueue), () => p.Stepped(2, 20_001, lines.Enqueue));
            var pair = lines.ToArray();
            Assert.True(pair.Length == 0 || pair.Length == 2 && pair[0].StartsWith(Paused, StringComparison.Ordinal) &&
                pair[1].StartsWith("lifecycle: hosted world resumed", StringComparison.Ordinal), string.Join(" | ", pair));
        }
    }

    [Fact]
    public void A_step_held_by_a_Kiln_tick_handler_is_named_not_blamed_on_the_pause_menu()
    {
        // HTR, 2026-12-10: "kiln permissions" waited 2618 ms for the disk in the server's Pre and the line said "pause menu"
        PreTiming.ResetForTests();
        long now = 1_000_000;
        PreTiming.Clock = () => now;
        try
        {
            var lines = new List<string>();
            var p = new HostedPause();
            p.Stepped(7, 10_000, lines.Add, PreTiming.LastWorst);
            var label = new PreTiming.Label("kiln permissions");
            PreTiming.BeginStep();
            PreTiming.BeginWork();
            now += PreTiming.TicksOf(5);
            PreTiming.Enter(label);
            now += PreTiming.TicksOf(1200);  // the handler waits for the disk
            p.Frame(11_205, lines.Add, PreTiming.Holding);
            Assert.Equal([Paused + "7 (no step for 1205 ms; held by Kiln's tick, not the pause menu: \"kiln permissions\" has run for 1200 ms (Kiln's part of the step: 1205 ms))"], lines);
            now += PreTiming.TicksOf(1418);
            PreTiming.Leave();
            PreTiming.Account(label, PreTiming.TicksOf(2618));
            PreTiming.EndWork();
            Assert.Null(PreTiming.Holding());  // the step left Kiln's part: nothing of Kiln holds it
            p.Stepped(8, 12_630, lines.Add, PreTiming.LastWorst);
            Assert.Equal("lifecycle: hosted world resumed at step 8 after 2.6 s (Kiln's slowest in the held step: \"kiln permissions\" took 2618 ms)", lines[1]);

            // the game holds the step (or the pause menu): Kiln is not in its part, the line says what it said before
            p.Frame(14_000, lines.Add, PreTiming.Holding);
            Assert.Equal(Paused + "8 (no step for 1370 ms; the pause menu of a world hosted offline stops it)", lines[2]);
        }
        finally
        {
            PreTiming.ResetForTests();
        }
    }

    [Fact]
    public void A_new_world_starts_without_a_resume_line()
    {
        var lines = new List<string>();
        var p = new HostedPause();
        p.Stepped(100, 1_000, lines.Add);
        p.Frame(5_000, lines.Add);
        Assert.Single(lines);
        p.Reset();                            // the world ended (or a new one starts)
        Assert.False(p.Paused);
        p.Frame(9_000, lines.Add);            // no step of the new world yet
        p.Stepped(1, 20_000, lines.Add);      // its first step: no "resumed"
        Assert.Single(lines);
    }

    [Fact]
    public void A_step_held_by_a_mods_Post_names_it_in_both_paused_and_resumed_lines()
    {
        PreTiming.ResetForTests();
        long now = 1_000_000;
        PreTiming.Clock = () => now;
        try
        {
            var lines = new List<string>();
            var p = new HostedPause();
            p.Stepped(7, 10_000, lines.Add, PreTiming.LastWorst);
            var postLabel = new PreTiming.Label("mod reward-overhaul (Post)", "Post", "mod reward-overhaul");

            // Pre finished quickly; then Post enters the mod's Post handler and stalls.
            PreTiming.BeginStep();
            PreTiming.BeginWork();
            now += PreTiming.TicksOf(2);
            PreTiming.EndWork();

            PreTiming.BeginWork();
            PreTiming.Enter(postLabel, now);
            now += PreTiming.TicksOf(1000);
            p.Frame(11_002, lines.Add, PreTiming.Holding);
            Assert.Equal([Paused + "7 (no step for 1002 ms; held by Kiln's tick, not the pause menu: \"mod reward-overhaul (Post)\" has run for 1000 ms (Kiln's part of the step: 1000 ms))"], lines);

            now += PreTiming.TicksOf(2554);
            PreTiming.Leave();
            PreTiming.Account(postLabel, PreTiming.TicksOf(3554));
            PreTiming.EndWork();

            p.Stepped(8, 13_560, lines.Add, PreTiming.LastWorst);
            Assert.Equal("lifecycle: hosted world resumed at step 8 after 3.6 s (Kiln's slowest in the held step: \"mod reward-overhaul (Post)\" took 3554 ms)", lines[1]);
        }
        finally
        {
            PreTiming.ResetForTests();
        }
    }

    // ---- Native hold / last_slow attribution through kiln.internal.tickstats.host v2 (and v1 fallback) ----

    private static string? s_fakeNativeHold;
    private static string? s_fakeNativeLastSlowName;
    private static float s_fakeNativeLastSlowMs;
    private static string? s_recordedNoteSlowName;
    private static float s_recordedNoteSlowMs;
    private static unsafe void* s_fakeServiceTable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void* FakeService(KilnStr name, uint minVersion)
    {
        if (name.ToString() == "kiln.internal.tickstats.host" && minVersion <= 2) return s_fakeServiceTable;
        return null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void FakeNoteSlow(byte* name, nuint len, float ms)
    {
        s_recordedNoteSlowName = name != null && len > 0 ? Encoding.UTF8.GetString(name, (int)len) : null;
        s_recordedNoteSlowMs = ms;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe nuint FakeCurrentHold(byte* dst, nuint cap)
    {
        var s = s_fakeNativeHold;
        if (string.IsNullOrEmpty(s) || dst == null || cap == 0) return 0;
        var bytes = Encoding.UTF8.GetBytes(s);
        var n = Math.Min((nuint)bytes.Length, cap);
        bytes.AsSpan(0, (int)n).CopyTo(new Span<byte>(dst, (int)n));
        return n;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe nuint FakeLastSlow(byte* dst, nuint cap, float* msOut)
    {
        if (msOut != null) *msOut = 0;
        var s = s_fakeNativeLastSlowName;
        if (string.IsNullOrEmpty(s) || dst == null || cap == 0 || s_fakeNativeLastSlowMs <= 0) return 0;
        var bytes = Encoding.UTF8.GetBytes(s);
        var n = Math.Min((nuint)bytes.Length, cap);
        bytes.AsSpan(0, (int)n).CopyTo(new Span<byte>(dst, (int)n));
        if (msOut != null) *msOut = s_fakeNativeLastSlowMs;
        return n;
    }

    private static unsafe HostRuntime NewTestRuntime(KilnApi* api, HostedPause pause, List<string> lines)
    {
        var host = (HostRuntime)RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(HostRuntime).GetField("_api", fields)!.SetValue(host, Pointer.Box(api, typeof(KilnApi*)));
        typeof(HostRuntime).GetField("_hostedPause", fields)!.SetValue(host, pause);
        typeof(HostRuntime).GetField("_infoLine", fields)!.SetValue(host, (Action<string>)lines.Add);
        return host;
    }

    [Fact]
    public unsafe void Native_hold_and_last_slow_attribute_pause_and_resume_when_managed_PreTiming_is_idle()
    {
        PreTiming.ResetForTests();
        s_fakeNativeHold = "kiln-build voxel save";
        s_fakeNativeLastSlowName = "kiln-build voxel save";
        s_fakeNativeLastSlowMs = 3512.4f;
        var table = new HostRuntime.TickStatsHostApi
        {
            Size = (uint)sizeof(HostRuntime.TickStatsHostApi),
            Version = 2,
            NoteSlow = &FakeNoteSlow,
            CurrentHold = &FakeCurrentHold,
            LastSlow = &FakeLastSlow,
        };
        s_fakeServiceTable = &table;
        try
        {
            var lines = new List<string>();
            var p = new HostedPause();
            var stepAt = Environment.TickCount64 - HostedPause.PausedMs - 250;
            p.Stepped(42, stepAt, lines.Add);
            var api = new KilnApi { World = &HostedWorld, Service = &FakeService };
            var host = NewTestRuntime(&api, p, lines);

            // UiTick trips HostedPause.Frame while managed PreTiming is idle -> reports native hold label.
            host.UiTick(1);
            Assert.True(p.Paused);
            Assert.Single(lines);
            Assert.Contains("held by Kiln's tick, not the pause menu: \"kiln-build voxel save\"", lines[0], StringComparison.Ordinal);

            // Stepped resumes while managed PreTiming is idle -> reports native last_slow label and ms.
            p.Stepped(43, stepAt + 3_500, lines.Add, host.ReadLastWorstWords);
            Assert.False(p.Paused);
            Assert.Equal("lifecycle: hosted world resumed at step 43 after 3.5 s (Kiln's slowest in the held step: \"kiln-build voxel save\" took 3512 ms)", lines[1]);

            // When both managed and native are idle, falls back to the pause-menu line and no resume tail.
            s_fakeNativeHold = null;
            s_fakeNativeLastSlowName = null;
            s_fakeNativeLastSlowMs = 0;
            p.Frame(stepAt + 5_000, lines.Add, host.ReadHoldingWords);
            Assert.Contains("the pause menu of a world hosted offline stops it", lines[2], StringComparison.Ordinal);
            p.Stepped(44, stepAt + 7_000, lines.Add, host.ReadLastWorstWords);
            Assert.Equal("lifecycle: hosted world resumed at step 44 after 3.5 s", lines[3]);
        }
        finally
        {
            s_fakeServiceTable = null;
            s_fakeNativeHold = null;
            s_fakeNativeLastSlowName = null;
            s_fakeNativeLastSlowMs = 0;
            PreTiming.ResetForTests();
        }
    }

    [Fact]
    public unsafe void Managed_holding_wins_over_outer_native_hold_and_slower_handler_wins_on_resume()
    {
        PreTiming.ResetForTests();
        long now = 1_000_000;
        PreTiming.Clock = () => now;
        s_fakeNativeHold = "kiln service host";
        s_fakeNativeLastSlowName = "kiln-build voxel save";
        s_fakeNativeLastSlowMs = 1200f;
        var table = new HostRuntime.TickStatsHostApi
        {
            Size = (uint)sizeof(HostRuntime.TickStatsHostApi),
            Version = 2,
            NoteSlow = &FakeNoteSlow,
            CurrentHold = &FakeCurrentHold,
            LastSlow = &FakeLastSlow,
        };
        s_fakeServiceTable = &table;
        try
        {
            var lines = new List<string>();
            var p = new HostedPause();
            p.Stepped(7, 10_000, lines.Add);
            var api = new KilnApi { World = &HostedWorld, Service = &FakeService };
            var host = NewTestRuntime(&api, p, lines);

            var label = new PreTiming.Label("mod my-mod");
            PreTiming.BeginStep();
            PreTiming.BeginWork();
            now += PreTiming.TicksOf(5);
            PreTiming.Enter(label);
            now += PreTiming.TicksOf(1200);

            // Both managed PreTiming ("mod my-mod") and outer native ("kiln service host") are active -> prefers managed!
            p.Frame(11_205, lines.Add, host.ReadHoldingWords);
            Assert.Equal([Paused + "7 (no step for 1205 ms; held by Kiln's tick, not the pause menu: \"mod my-mod\" has run for 1200 ms (Kiln's part of the step: 1205 ms))"], lines);

            // Case 1: Managed had a 60 ms call while native had a 1200 ms stall -> slower native wins on resume!
            PreTiming.Leave();
            PreTiming.Account(label, PreTiming.TicksOf(60));
            PreTiming.EndWork();
            p.Stepped(8, 11_805, lines.Add, host.ReadLastWorstWords);
            Assert.Equal("lifecycle: hosted world resumed at step 8 after 1.8 s (Kiln's slowest in the held step: \"kiln-build voxel save\" took 1200 ms)", lines[1]);

            // Case 2: Managed had an 1800 ms call while native had a 1200 ms stall -> slower managed wins on resume!
            PreTiming.BeginStep();
            PreTiming.Account(label, PreTiming.TicksOf(1800));
            p.Frame(13_500, lines.Add, host.ReadHoldingWords);
            p.Stepped(9, 13_805, lines.Add, host.ReadLastWorstWords);
            Assert.Equal("lifecycle: hosted world resumed at step 9 after 2.0 s (Kiln's slowest in the held step: \"mod my-mod\" took 1800 ms)", lines[3]);

            // Case 3: Exact tie (e.g. NoteSlowest echoed managed ms into native) -> prefers managed full label!
            s_fakeNativeLastSlowName = "truncated-echo";
            s_fakeNativeLastSlowMs = 1800f;
            p.Frame(15_500, lines.Add, host.ReadHoldingWords);
            p.Stepped(10, 15_805, lines.Add, host.ReadLastWorstWords);
            Assert.Equal("lifecycle: hosted world resumed at step 10 after 2.0 s (Kiln's slowest in the held step: \"mod my-mod\" took 1800 ms)", lines[5]);
        }
        finally
        {
            s_fakeServiceTable = null;
            s_fakeNativeHold = null;
            s_fakeNativeLastSlowName = null;
            s_fakeNativeLastSlowMs = 0;
            PreTiming.ResetForTests();
        }
    }

    [Fact]
    public unsafe void TickStatsHostApi_layout_matches_native_v5_header()
    {
        if (IntPtr.Size != 8) return;
        Assert.Equal(88, sizeof(HostRuntime.TickStatsHostApi));
        Assert.Equal(56, sizeof(PredictionStateNative));
        Assert.Equal(96, sizeof(PredictionCorrectionsNative));
        Assert.Equal(16, sizeof(CombatHealthNative));
        HostRuntime.TickStatsHostApi s = default;
        var basePtr = (byte*)&s;
        Assert.Equal(0, (long)((byte*)&s.Size - basePtr));
        Assert.Equal(4, (long)((byte*)&s.Version - basePtr));
        Assert.Equal(8, (long)((byte*)&s.NoteSlow - basePtr));
        Assert.Equal(16, (long)((byte*)&s.EnterHold - basePtr));
        Assert.Equal(24, (long)((byte*)&s.LeaveHold - basePtr));
        Assert.Equal(32, (long)((byte*)&s.CurrentHold - basePtr));
        Assert.Equal(40, (long)((byte*)&s.LastSlow - basePtr));
        Assert.Equal(48, (long)((byte*)&s.PredictionState - basePtr));
        Assert.Equal(56, (long)((byte*)&s.NoteGc - basePtr));
        Assert.Equal(64, (long)((byte*)&s.SlowWithin - basePtr));
        Assert.Equal(72, (long)((byte*)&s.NoteStepTop - basePtr));
        Assert.Equal(80, (long)((byte*)&s.PredictionCorrections - basePtr));
        PredictionCorrectionsNative c = default;
        var cBase = (byte*)&c;
        Assert.Equal(0, (long)((byte*)&c.Size - cBase));
        Assert.Equal(4, (long)((byte*)&c.Count - cBase));
        Assert.Equal(8, (long)((byte*)&c.MaxM - cBase));
        Assert.Equal(12, (long)((byte*)&c.ServerStepMs - cBase));
        Assert.Equal(16, (long)((byte*)&c.ServerGapMs - cBase));
        Assert.Equal(20, (long)((byte*)&c.HandlerMs - cBase));
        Assert.Equal(24, (long)((byte*)&c.HandlerLen - cBase));
        Assert.Equal(32, (long)(c.Handler - cBase));
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct TickStatsHostV1
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<byte*, nuint, float, void> NoteSlow;
    }

    [Fact]
    public unsafe void V1_tickstats_host_table_still_supports_NoteSlow_and_ignores_v2_fields()
    {
        PreTiming.ResetForTests();
        s_recordedNoteSlowName = null;
        s_recordedNoteSlowMs = 0;
        var v1 = new TickStatsHostV1
        {
            Size = (uint)sizeof(TickStatsHostV1),
            Version = 1,
            NoteSlow = &FakeNoteSlow,
        };
        s_fakeServiceTable = &v1;
        try
        {
            var lines = new List<string>();
            var p = new HostedPause();
            var api = new KilnApi { World = &HostedWorld, Service = &FakeService };
            var host = NewTestRuntime(&api, p, lines);

            Assert.Null(host.ReadHoldingWords());
            Assert.Null(host.ReadLastWorstWords());

            var label = new PreTiming.Label("kiln v1 compat");
            PreTiming.BeginStep();
            PreTiming.Account(label, PreTiming.TicksOf(85));
            host.NoteSlowest();
            Assert.Equal("kiln v1 compat", s_recordedNoteSlowName);
            Assert.InRange(s_recordedNoteSlowMs, 84f, 86f);
        }
        finally
        {
            s_fakeServiceTable = null;
            s_recordedNoteSlowName = null;
            s_recordedNoteSlowMs = 0;
            PreTiming.ResetForTests();
        }
    }
}
