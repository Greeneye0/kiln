// SPDX-License-Identifier: MIT
// A game hosting its world: one kiln.log line when the hosted server world stops stepping (the pause menu of a world hosted
// offline) and one when it steps again (since 0.2.0-dev.32.17; Ugano27's report could not tell the two apart).
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
}
