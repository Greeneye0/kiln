// SPDX-License-Identifier: MIT
using Kiln.Host;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>Kiln's service tick in the main menu: it says how long it has been since the one before, so a limit Kiln means in
/// seconds (<see cref="TickInfo.LimitSeconds"/>) runs out there too. A pet's revive whose world closed while its cost was
/// being taken gets its answer from such a limit.</summary>
public sealed class MenuTickTests : ModsFixture
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint NoWorld(uint kind) => 0;

    [Fact]
    public unsafe void The_menus_service_tick_carries_its_real_time()
    {
        var api = new KilnApi { World = &NoWorld };
        using var mods = NewManager(new FakeHost());
        var host = (HostRuntime)RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        void Set(string field, object value) =>
            typeof(HostRuntime).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, value);
        Set("_api", Pointer.Box(&api, typeof(KilnApi*)));
        Set("_hostedPause", new HostedPause());
        Set("_drive", new object());
        Set("_mods", mods);
        Set("_modsLoaded", true);
        var ticks = new List<(double Wall, double Limit)>();
        using var reg = ServiceTick.Add("menu tick test", (in TickInfo t) => ticks.Add((t.WallDeltaMs, t.LimitSeconds)));
        host.UiTick(1);
        Thread.Sleep(60);
        host.UiTick(2);
        host.UiTick(3);  // the next UI frame: not due yet
        Assert.Equal(2, ticks.Count);
        Assert.Equal((0, 0), ticks[0]);  // nothing before it to measure from
        Assert.InRange(ticks[1].Wall, 33, 60_000);
        Assert.InRange(ticks[1].Limit, 0.033, 0.04);
    }

    /// <summary>The player reports' "kiln blocks data took 552 ms in Pre (370 ms of this step were GC pauses…)": no world had
    /// stepped, the menu's tick began no timed step, and the line counted every pause since the game's process started.</summary>
    [Fact]
    public unsafe void A_slow_menu_tick_counts_only_its_own_gc_pauses()
    {
        var api = new KilnApi { World = &NoWorld };
        using var mods = NewManager(new FakeHost());
        var host = (HostRuntime)RuntimeHelpers.GetUninitializedObject(typeof(HostRuntime));
        void Set(string field, object value) =>
            typeof(HostRuntime).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, value);
        Set("_api", Pointer.Box(&api, typeof(KilnApi*)));
        Set("_hostedPause", new HostedPause());
        Set("_drive", new object());
        Set("_mods", mods);
        Set("_modsLoaded", true);
        Set("_menuStep", 4242UL);  // a step number no other test's tick had
        var now = 1_000_000L;
        var paused = TimeSpan.Zero;
        var lines = new List<string>();
        PreTiming.ResetForTests();
        try
        {
            PreTiming.Clock = () => now;
            PreTiming.Pause = () => paused;
            PreTiming.Warn = lines.Add;
            PreTiming.BeginStep();  // as in a game where no world has stepped yet: the baseline is zero
            paused = TimeSpan.FromMilliseconds(400);  // the runtime's start and the mods' load paused this long
            using var reg = ServiceTick.Add("menu slow test", (in TickInfo _) => now += PreTiming.TicksOf(300));
            host.UiTick(1);
            Assert.Equal("menu slow test took 300 ms in Pre", Assert.Single(lines, l => l.StartsWith("menu slow test", StringComparison.Ordinal)));
        }
        finally
        {
            PreTiming.ResetForTests();
        }
    }
}
