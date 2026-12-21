// SPDX-License-Identifier: MIT
// R6 (Kiln 1.0, the late-call plan's decision 3; DECISIONS "Late calls from unloaded mods: the 1.0 plan"): a LIVE mod's call
// to a Kiln.Ui member with no mod on the thread (its own thread, a timer, the rest of an await; off the tick thread) is that
// mod's, so what it adds goes when the mod unloads. Before, it was kept as Kiln's own for good (UiModCalls.TryCaller read the
// thread's mod only). And UiModCalls.Invoke runs no code of a gone mod: one that unloaded (as before) or a boot author's after
// its OnBoot returned (before 1.0 that still ran).
using System.Reflection;
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace UiLateCallTestSuite;

[Collection(UiSerial.Name)]
public sealed class UiAttributionTests : IDisposable
{
    private readonly IKilnBackend _previous = Backend.Current;
    private readonly string _root = KilnPaths.Root;
    private readonly string? _config =
        (string?)typeof(KilnPaths).GetField("_config", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
    private readonly string _temporary = Directory.CreateTempSubdirectory("kiln-ui-r6-").FullName;
    private readonly FakeUiTable.Backend _backend = new();
    private readonly List<ModContext> _mods = [];
    private static int _next;

    public UiAttributionTests()
    {
        FakeUiTable.Install();
        Backend.Current = _backend;
        UiNative.ResetForTests();
        KilnPaths.Root = _temporary;
        KilnPaths.Config = _temporary;
        ModAttribution.ForgetLogged();
        _backend.TickThreadId = Environment.CurrentManagedThreadId;  // this thread is the tick; a worker is not
    }

    public void Dispose()
    {
        foreach (var mod in _mods) mod.Retire();
        KilnPaths.Root = _root;
        KilnPaths.Config = _config!;
        Backend.Current = _previous;
        UiNative.ResetForTests();
        FakeUiTable.Free();
        ModAttribution.ForgetLogged();
        Directory.Delete(_temporary, recursive: true);
    }

    private ModContext Mod()
    {
        var n = Interlocked.Increment(ref _next);
        var id = $"r6-ui-{n}";
        var mod = HostAccess.CreateContext(new ModInfo(id, id, "1.0.0", _temporary), 0x7c00ul + (ulong)n, _temporary);
        _mods.Add(mod);
        return mod;
    }

    // The mod's own thread (a timer, the rest of an await): no mod on it, the flow of the mod that started it.
    private static void OnItsOwnThread(ModContext? mod, Action call)
    {
        Exception? error = null;
        var flow = ModAttribution.Enter(mod);
        try
        {
            var worker = new Thread(() =>
            {
                try { call(); }
                catch (Exception e) { error = e; }
            }) { IsBackground = true };
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        }
        finally { ModAttribution.Restore(flow); }
        if (error is not null) throw new Xunit.Sdk.XunitException("the worker threw: " + error);
    }

    [Fact]
    public void A_live_mods_HUD_line_and_frame_handler_from_its_own_thread_are_its_own_and_go_when_it_unloads()
    {
        var mod = Mod();
        HudLine? line = null;
        Action<UiDraw> draw = static _ => { };
        var handlers = UiEngine.FrameHandlers.Count;
        OnItsOwnThread(mod, () =>
        {
            line = UiEngine.AddHud("r6.own-thread", HudAnchor.TopLeft);
            Ui.Frame += draw;
        });
        Assert.Same(mod, line!.Owner);  // before R6: null, Kiln's own
        Assert.Same(line, UiEngine.FindHud("r6.own-thread"));
        Assert.Equal(handlers + 1, UiEngine.FrameHandlers.Count);
        mod.Retire();                   // its unload takes both; before R6 they stayed for the process
        Assert.Null(UiEngine.FindHud("r6.own-thread"));
        Assert.Equal(handlers, UiEngine.FrameHandlers.Count);

        // after the unload the same thread's call is late: nothing added, logged once, no throw
        OnItsOwnThread(mod, () => Assert.True(UiEngine.AddHud("r6.own-thread", HudAnchor.TopLeft).Disposed));
        Assert.Null(UiEngine.FindHud("r6.own-thread"));
        lock (_backend.Logs)
            Assert.Contains(_backend.Logs, l => l.Contains($"{mod.Info.Id}: Hud.Show was called after the mod unloaded, so it did nothing", StringComparison.Ordinal));
    }

    [Fact]
    public void Kiln_own_calls_stay_Kiln_own_on_a_worker_with_no_flow_and_on_the_tick_under_a_mods_flow()
    {
        HudLine? worker = null;
        OnItsOwnThread(null, () => worker = UiEngine.AddHud("r6.kiln-worker", HudAnchor.TopLeft));
        var mod = Mod();
        // on the tick, Kiln's own code clears CurrentMod (not always the flow) around what it adds for itself inside a mod's
        // entry: that stays Kiln's (the flow never names a mod on the tick thread)
        var flow = ModAttribution.Enter(mod);
        HudLine tick;
        try { tick = UiEngine.AddHud("r6.kiln-tick", HudAnchor.TopLeft); }
        finally { ModAttribution.Restore(flow); }
        try
        {
            Assert.Null(worker!.Owner);
            Assert.Null(tick.Owner);
            mod.Retire();
            Assert.Same(tick, UiEngine.FindHud("r6.kiln-tick"));
        }
        finally
        {
            UiEngine.RemoveHud(worker!);
            UiEngine.RemoveHud(tick);
        }
    }

    // The retired instance on the thread keeps its "the mod is unloading" (RequireAlive), and the call is logged as before.
    [Fact]
    public void The_retired_instance_on_the_thread_keeps_its_unloading_throw()
    {
        var mod = Mod();
        mod.Retire();
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = mod;
        try
        {
            Assert.Equal("the mod is unloading",
                Assert.Throws<InvalidOperationException>(() => UiEngine.AddHud("r6.retired", HudAnchor.TopLeft)).Message);
        }
        finally { ModContext.CurrentMod = outer; }
        Assert.Null(UiEngine.FindHud("r6.retired"));
        lock (_backend.Logs)
            Assert.Contains(_backend.Logs, l => l.Contains($"{mod.Info.Id}: Hud.Show was called after the mod unloaded", StringComparison.Ordinal));
    }

    [Fact]
    public void Invoke_runs_no_code_of_a_boot_author_after_its_OnBoot()
    {
        var boot = Mod();
        var ran = 0;
        Assert.True(UiModCalls.Invoke(boot, _ => ran++, 0, "r6 test callback"));  // during OnBoot: runs
        boot.EndBoot();
        Assert.False(UiModCalls.Invoke(boot, _ => ran++, 0, "r6 test callback"));  // before R6: ran (Alive only)
        Assert.False(UiModCalls.Invoke(boot, _ => ran++, 0, "r6 test callback", requireRun: true));
        Assert.Equal(1, ran);
        lock (_backend.Logs)
            Assert.Single(_backend.Logs, l => l.Contains($"{boot.Info.Id}: its r6 test callback was skipped", StringComparison.Ordinal));
        var live = Mod();
        Assert.True(UiModCalls.Invoke(live, _ => ran++, 0, "r6 test callback"));  // a live mod's code runs as before
        Assert.True(UiModCalls.Invoke<int>(null, _ => ran++, 0, "r6 test callback"));  // and Kiln's own
        Assert.Equal(3, ran);
    }
}
