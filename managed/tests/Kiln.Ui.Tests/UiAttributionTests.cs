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

#pragma warning disable KILNX033 // the experimental surface under test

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

    // What a live mod adds from its own thread is its own since R6, so what reads it back, changes it or takes it away from
    // there has to look under that mod too. In 0.2.0-dev.33.23 both sides were Kiln's (no mod), and each pair worked.
    [Fact]
    public void A_live_mod_reads_back_and_takes_away_on_its_own_thread_what_it_added_there()
    {
        var mod = Mod();
        var chest = new EntityId(0x4100);
        OnItsOwnThread(mod, () =>
        {
            UiEngine.AddHud("r6.pair", HudAnchor.TopLeft);
            Hud.Remove("r6.pair");
            Assert.Null(UiEngine.FindHud("r6.pair"));

            Ui.ShieldBars.Set(chest, 30);
            Assert.Equal(30, Ui.ShieldBars.Get(chest));
            Ui.ShieldBars.Clear(chest);
            Assert.Equal(0, Ui.ShieldBars.Get(chest));
            Ui.ShieldBars.Set(chest, 40);
            Ui.ShieldBars.ClearAll();
            Assert.Equal(0, Ui.ShieldBars.Get(chest));
        });

        // these add only with kiln-core there, so what the mod's own Set keeps goes in directly
        var hint = new GameHint("Sort") { Key = new KeyChord('G', KeyMods.None) };
        var row = new GameScreenRow(HudScreen.FlameAltar, "Reach");
        var mark = new GameCompassMark(new WorldPosition(10, 0, 20));
        var slot = new SlotMark(Color.Red);
        var hints = Entries(typeof(GameHintsRuntime));
        var rows = Entries(typeof(GameScreenRowsRuntime));
        var compass = Static(typeof(GameCompassRuntime), "_marks");
        var before = compass.GetValue(null);
        var marks = (System.Collections.Concurrent.ConcurrentDictionary<(ModContext? Mod, uint Item), SlotMark>)Static(typeof(UiInventoryBridge), "Marks").GetValue(null)!;
        void Seed(string id)
        {
            hints.Add(New(typeof(GameHintsRuntime), "Entry", mod, id, hint, 1L));
            rows.Add(New(typeof(GameScreenRowsRuntime), "Entry", mod, id, row, 1L));
            var type = typeof(GameCompassRuntime).GetNestedType("Mark", BindingFlags.NonPublic)!;
            var one = Array.CreateInstance(type, 1);
            one.SetValue(Activator.CreateInstance(type, [mod, id, mark]), 0);
            compass.SetValue(null, one);
            marks[(mod, chest.Value)] = slot;
        }
        try
        {
            Seed("one");
            OnItsOwnThread(mod, () =>
            {
                Assert.Same(hint, Ui.GameHints.Get("one"));
                Assert.Same(row, Ui.GameScreenRows.Get("one"));
                Assert.Same(mark, Ui.GameCompass.Get("one"));
                Assert.Equal(slot, Ui.Inventory.MarkOf(chest));
                Assert.True(Ui.GameHints.Remove("one"));
                Assert.True(Ui.GameScreenRows.Remove("one"));
                Assert.True(Ui.GameCompass.Remove("one"));
                Ui.Inventory.Unmark(chest);
            });
            Assert.False(marks.ContainsKey((mod, chest.Value)));
            Seed("two");
            OnItsOwnThread(mod, () =>
            {
                Ui.GameHints.Clear();
                Ui.GameScreenRows.Clear();
                Ui.GameCompass.Clear();
                Ui.Inventory.ClearMarks();
            });
            Assert.Null(GameHintsRuntime.Get(mod, "two"));
            Assert.Null(GameScreenRowsRuntime.Get(mod, "two"));
            Assert.Null(GameCompassRuntime.Get(mod, "two"));
            Assert.False(marks.ContainsKey((mod, chest.Value)));
        }
        finally
        {
            GameHintsRuntime.RemoveOwnedBy(mod);
            GameScreenRowsRuntime.RemoveOwnedBy(mod);
            compass.SetValue(null, before);
            marks.TryRemove((mod, chest.Value), out _);
        }
    }

    private static FieldInfo Static(Type type, string field) => type.GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!;
    private static System.Collections.IList Entries(Type runtime) => (System.Collections.IList)Static(runtime, "Entries").GetValue(null)!;
    private static object New(Type runtime, string nested, params object?[] args) =>
        Activator.CreateInstance(runtime.GetNestedType(nested, BindingFlags.NonPublic)!, args)!;

    // The mod whose code the callbacks are owns the section and the row, before the mod whose thread it happens on (as in
    // 0.2.0-dev.33.23): a library's page, added from another mod's worker, stays when that other mod unloads.
    [Fact]
    public void A_librarys_section_and_settings_row_added_on_another_mods_thread_are_the_librarys()
    {
        var app = Mod();
        var library = Mod();
        var load = new System.Runtime.Loader.AssemblyLoadContext("r6-ui-library", isCollectible: true);
        try
        {
            var code = load.LoadFromAssemblyPath(typeof(UiLibraryCallbacks).Assembly.Location);
            ModContext.Remember(code, library);
            var type = code.GetType(typeof(UiLibraryCallbacks).FullName!)!;
            var draw = (Action<UiDraw, UiMenuPageContext>)type.GetMethod(nameof(UiLibraryCallbacks.Draw))!.Invoke(null, null)!;
            var click = (Action)type.GetMethod(nameof(UiLibraryCallbacks.Click))!.Invoke(null, null)!;
            OnItsOwnThread(app, () =>
            {
                Assert.True(Ui.AddMenuSection(library.Info.Id, new UiMenuSection { Title = "Library", Draw = draw }).Added);
                Ui.AddSettingsActions(library.Info.Id, new UiSettingsActions { Buttons = [new UiSettingsAction("Run", click)] });
            });
            Assert.Same(library, Assert.Single(MenuSections.Of(library.Info.Id)).Owner);
            Assert.Same(library, Assert.Single(SettingsActions.Of(library.Info.Id)).Owner);
            // callbacks of no mod's code: the mod whose thread it is (its unload takes them)
            OnItsOwnThread(app, () => Ui.AddMenuSection(app.Info.Id, new UiMenuSection { Title = "App", Draw = static (_, _) => { } }));
            Assert.Same(app, Assert.Single(MenuSections.Of(app.Info.Id)).Owner);
        }
        finally
        {
            MenuSections.ResetForTests();
            SettingsActions.ResetForTests();
            load.Unload();
        }
    }

    // Kiln's own window, screen and frame handler, made at a first use on a live mod's own thread, stay Kiln's: the mod's
    // unload would take the link prompt away from every other mod (0.2.0-dev.33.23: Kiln's).
    [Fact]
    public void Kilns_own_window_and_frame_handler_first_made_on_a_live_mods_thread_stay_Kilns()
    {
        var mod = Mod();
        UiWindow? window = null;
        var ensure = typeof(UrlPromptDialog).GetMethod("Window", BindingFlags.NonPublic | BindingFlags.Static)!;
        var kept = Static(typeof(UrlPromptDialog), "_window");
        var before = kept.GetValue(null);
        var handlers = UiEngine.FrameHandlers.Count;
        kept.SetValue(null, null);
        var draw = typeof(UiInventoryBridge).GetMethod("EnsureDrawing", BindingFlags.NonPublic | BindingFlags.Static)!;
        var drawing = Static(typeof(UiInventoryBridge), "_drawing");
        var drew = drawing.GetValue(null);
        drawing.SetValue(null, 0);
        try
        {
            OnItsOwnThread(mod, () =>
            {
                window = (UiWindow)ensure.Invoke(null, null)!;
                draw.Invoke(null, null);
            });
            Assert.Null(window!.Owner);
            Assert.Equal(handlers + 1, UiEngine.FrameHandlers.Count);
            Assert.Null(UiEngine.FrameHandlers.Snapshot()[^1].Owner);
            mod.Retire();
            Assert.False(window.Disposed);
            Assert.Equal(handlers + 1, UiEngine.FrameHandlers.Count);
        }
        finally
        {
            window?.Dispose();
            kept.SetValue(null, before);
            UiEngine.FrameHandlers.Remove(UiEngine.FrameHandlers.Snapshot().LastOrDefault().Fn);
            drawing.SetValue(null, drew);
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

    // The handler Kiln.Ui added to Kiln's own tick under that name; null when it is not there.
    private static TickHandler? TickOf(string name)
    {
        var entries = (Array)typeof(ServiceTick).GetField("_entries", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        return entries.Cast<object>().Where(e => (string)e.GetType().GetField("Name")!.GetValue(e)! == name)
            .Select(e => (TickHandler)e.GetType().GetField("Handler")!.GetValue(e)!).SingleOrDefault();
    }

    private static void RunTick(string name)
    {
        var tick = HostAccess.Tick(1, 0, 2, 0, 40);
        TickOf(name)!(in tick);
    }

    // The mod unloads while its own thread is inside a member (live at the member's check of the caller, gone at the next).
    // 33.x filed the call as Kiln's and threw nothing; an exception nobody catches on such a thread ends the game. The call
    // runs on and what it added goes again.
    [Fact]
    public void A_mod_that_unloads_during_its_own_threads_call_is_not_thrown_at_and_leaves_nothing()
    {
        UiModCalls.ForgetRetiredForTests();  // what an earlier test's gone mod left waits up to two minutes
        var mod = Mod();
        UiWindow? window = null;
        var after = UiModCalls.RetireAgainAfter;
        UiModCalls.RetireAgainAfter = TimeSpan.Zero;
        try
        {
            OnItsOwnThread(mod, () => window = Ui.Window("r6 unload race", static _ => { }));
            Assert.Same(mod, window!.Owner);
            mod.Retire();
            Assert.DoesNotContain(window, UiEngine.Windows);
            OnItsOwnThread(mod, () => UiEngine.AddWindow(window));  // the rest of the call, after the unload
            Assert.Contains(window, UiEngine.Windows);
            RunTick("kiln ui unload race");                         // on Kiln's own tick, so never while the game goes down
            Assert.DoesNotContain(window, UiEngine.Windows);
            var image = new UiImage { Handle = 1, Owner = mod };    // the same for an image its thread was still loading
            OnItsOwnThread(mod, () => UiEngine.TrackImage(image));
            Assert.Equal(1ul, image.Handle);
            RunTick("kiln ui unload race");
            Assert.Equal(0ul, image.Handle);
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = mod;                            // the retired instance on the thread: as before
            try { Assert.Throws<InvalidOperationException>(() => UiEngine.AddWindow(window)); }
            finally { ModContext.CurrentMod = outer; }
        }
        finally
        {
            UiModCalls.RetireAgainAfter = after;
            UiModCalls.ForgetRetiredForTests();
        }
    }

    // The mod is still live at the member's last look at it and gone when the member adds: nothing in the member sees that.
    // Its thread can stand still at that point for any time, so one look a second after the unload is not enough either.
    [Fact]
    public void What_a_mods_own_thread_adds_after_its_unload_goes_whenever_it_comes()
    {
        UiModCalls.ForgetRetiredForTests();
        var pages = Static(typeof(UiEngine), "_configPages");
        Array Pages() => (Array)pages.GetValue(null)!;
        var mod = Mod();
        var before = Pages();
        var after = UiModCalls.RetireAgainAfter;
        UiModCalls.RetireAgainAfter = TimeSpan.Zero;
        try
        {
            OnItsOwnThread(mod, () => Ui.AddConfigPage(mod.Info.Id, static _ => { }));
            var added = Pages();
            Assert.Equal(before.Length + 1, added.Length);
            mod.Retire();
            Assert.Equal(before.Length, Pages().Length);
            Assert.NotNull(TickOf("kiln ui unload race"));
            for (var i = 0; i < UiModCalls.RetireAgainTimes; i++)
            {
                pages.SetValue(null, added);  // the rest of the member (Ui.AddConfigPage adds after its last look at the mod)
                RunTick("kiln ui unload race");
                Assert.Equal(before.Length, Pages().Length);
            }
            Assert.Null(TickOf("kiln ui unload race"));  // and no tick is left for a mod long gone
            var onTheTick = Mod();
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = onTheTick;  // a mod that only calls from its callbacks unloads between them: once is enough
            try { Ui.AddConfigPage(onTheTick.Info.Id, static _ => { }); }
            finally { ModContext.CurrentMod = outer; }
            onTheTick.Retire();
            Assert.Null(TickOf("kiln ui unload race"));
        }
        finally
        {
            pages.SetValue(null, before);
            UiModCalls.RetireAgainAfter = after;
            UiModCalls.ForgetRetiredForTests();
        }
    }

    [Fact]
    public void The_later_clean_ups_of_a_gone_mod_do_not_keep_it_loaded()
    {
        UiModCalls.ForgetRetiredForTests();
        try
        {
            var gone = CalledFromItsOwnThreadAndUnloaded();
            Assert.NotNull(TickOf("kiln ui unload race"));
            for (var i = 0; i < 20 && gone.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.False(gone.IsAlive, "the unload race's list holds the mod");
        }
        finally { UiModCalls.ForgetRetiredForTests(); }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private WeakReference CalledFromItsOwnThreadAndUnloaded()
    {
        var mod = HostAccess.CreateContext(new ModInfo("r6-ui-weak", "r6-ui-weak", "1.0.0", _temporary), 0x7bfful, _temporary);
        OnItsOwnThread(mod, () => UiModCalls.Watch(mod));
        mod.Retire();
        return new WeakReference(mod);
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

    // The frame's fault count is for callbacks that throw: a gone mod's was skipped, so it is let go of without the
    // "threw 5 times" that would send its author looking for an exception.
    [Fact]
    public void A_skipped_callback_of_a_gone_mod_is_dropped_and_not_called_a_throw()
    {
        var boot = Mod();
        object key = new(), other = new();
        boot.EndBoot();
        Assert.True(UiEngine.Fault(key, boot, "a frame handler"));
        lock (_backend.Logs) Assert.DoesNotContain(_backend.Logs, l => l.Contains("threw 5 times", StringComparison.Ordinal));
        var live = Mod();
        Assert.Equal([false, false, false, false, true], Enumerable.Range(0, 5).Select(_ => UiEngine.Fault(other, live, "a frame handler")));
        lock (_backend.Logs) Assert.Contains(_backend.Logs, l => l.Contains($"a frame handler ({live.Info.Id}) threw 5 times", StringComparison.Ordinal));
    }
}

/// <summary>A library mod's callbacks: in the copy of this assembly loaded for a mod, their methods are that mod's code.</summary>
public static class UiLibraryCallbacks
{
    public static Action<UiDraw, UiMenuPageContext> Draw() => static (_, _) => { };
    public static Action Click() => static () => { };
}
