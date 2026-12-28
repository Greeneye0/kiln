// SPDX-License-Identifier: MIT
// Kiln.Ui's frame (render thread) and key (window thread) handling, demand/capture bookkeeping, and the Kiln menu
// (Forge's Mods screen + Controls screen).
namespace Kiln;

internal static class UiModCalls
{
    private static readonly HashSet<ModContext> Watched = new(ReferenceEqualityComparer.Instance);
    // The watched mods that called from a thread of their own (no mod on it): it can still be inside a member when they unload.
    private static readonly HashSet<ModContext> OwnThread = new(ReferenceEqualityComparer.Instance);
    private static readonly object Lock = new();

    /// <summary>A late call of <paramref name="api"/> (<see cref="ModContext.LateCall"/>, logged once) that
    /// <see cref="RequireAlive"/> does not refuse: no mod on the thread and the flow of a mod that unloaded (it would act as
    /// Kiln's own), or a boot author's code after its OnBoot. The member then adds nothing. A retired mod's own call still
    /// gets the existing "the mod is unloading".</summary>
    internal static bool Late(string api, ModContext? mod) => mod is not { Alive: false } && ModContext.LateCall(api, mod);

    /// <summary>The reason a Kiln.Ui member gives a late call where its answer carries one (a refused result, an inert
    /// handle's Detail).</summary>
    internal const string Unloaded = "the mod has unloaded";

    /// <summary>The handle a late call gets where the member returns one: disposing it does nothing. One shared instance.</summary>
    internal static IDisposable Nothing() => NoHandle;
    private static readonly IDisposable NoHandle = new UiEngine.Handle(static () => { });

    /// <summary>The calling mod of the Kiln.Ui member <paramref name="api"/> (null: Kiln's own call), or false for a late call:
    /// code of a mod that unloaded with no mod on its thread (its own thread, a timer, or an await that resumes after the
    /// unload), or of a boot author after its OnBoot. <see cref="ModContext.TryCaller(string, out ModContext?, LateCallKind)"/>
    /// logs that once per mod and API; the member then returns its "did nothing" value and throws nothing. A retired mod's own
    /// call (its instance on the thread) passes, logged as well, so a member's existing "the mod is unloading" throw
    /// (<see cref="RequireAlive"/>) stays as it was. A LIVE mod's call with no mod on the thread (its own thread, a timer, an
    /// await; off the tick thread) is that mod's (1.0, the late-call plan's decision 3, R6: its flow, through
    /// <see cref="ModContext.TryCallerOrRetired(string, System.Reflection.Assembly?, out ModContext?, Delegate?, LateCallKind)"/>),
    /// so what it adds goes when the mod unloads; before, it was kept as Kiln's own. A member without the "is unloading"
    /// throw asks <see cref="ModContext.TryCaller(string, out ModContext?, LateCallKind)"/> itself, which refuses every late
    /// shape. Any thread.</summary>
    internal static bool TryCaller(string api, out ModContext? mod) => TryCaller(api, null, out mod);

    /// <summary><see cref="TryCaller(string, out ModContext?)"/> for a member that, with no mod on the thread, takes the mod
    /// whose code it was handed first (<see cref="ModContext.OwnerOf"/> of <paramref name="code"/>: a handler, a provider).
    /// False also when that mod is gone (it unloaded, or a boot author after its OnBoot): code a gone mod hands over from its
    /// own thread is a late call, never the retired instance's own.</summary>
    internal static bool TryCaller(string api, Delegate? code, out ModContext? mod)
    {
        if (!ModContext.TryCallerOrRetired(api, null, out mod, code)) return false;
        // the retired instance on the thread: on to the member's "the mod is unloading" (RequireAlive), logged as before
        if (mod is { Alive: false }) ModContext.LateCall(api, mod);
        return true;
    }

    /// <summary>The caller of a member that reads back, changes or takes away what another member added for its caller (a
    /// hint, a row, a mark, a HUD line): the owner <see cref="TryCaller(string, out ModContext?)"/> gave it, so a live mod's
    /// own thread finds what it added there (1.0, the late-call plan's decision 3). False for every late shape, the retired
    /// instance's own call included: such a member has no "is unloading" throw to keep, and the mod's entries went with its
    /// unload. Any thread.</summary>
    internal static bool TryOwner(string api, out ModContext? mod) => ModContext.TryCaller(api, null, out mod);

    /// <summary><see cref="TryCaller(string, out ModContext?)"/> by the thread alone: null for a live mod's call off the tick,
    /// not the mod its flow names. For a member that asks more first, as before 1.0 (the calling code, the mod its callbacks
    /// are): the flow names only the mod whose thread it is, and comes last.</summary>
    internal static bool TryThreadsMod(string api, out ModContext? mod)
    {
        if (!ModContext.TryCallerOrRetired(api, out mod)) return false;
        if (mod is { Alive: false }) ModContext.LateCall(api, mod);  // on to its "the mod is unloading", logged as before
        return true;
    }

    /// <summary>The file a member's <paramref name="path"/> names: absolute, or relative to the folder of the calling mod
    /// (<paramref name="mod"/>, right from the member's caller check). With no mod on the thread 33.x looked beside the game
    /// instead, so a file the mod's folder does not have is looked for there too.</summary>
    internal static string FileOf(ModContext? mod, string path)
    {
        if (Path.IsPathRooted(path)) return path;
        var full = Path.Combine(ModFiles.ContentDirectory(mod?.Info.Directory ?? AppContext.BaseDirectory), path);
        if (!ModContext.FiledAsKilns(mod) || File.Exists(full)) return full;
        var before = Path.Combine(ModFiles.ContentDirectory(AppContext.BaseDirectory), path);
        return File.Exists(before) ? before : full;
    }

    /// <summary>The native owner id of a mod (0 = Kiln's own).</summary>
    public static ulong OwnerId(ModContext? mod) => mod?.Owner ?? 0;

    /// <summary>The refusal a retired mod's own call gets. A mod can also unload while its own thread is inside a member (no
    /// mod on the thread, still live when <see cref="TryCaller(string, out ModContext?)"/> asked): 33.x filed that call as
    /// Kiln's and threw nothing, and on such a thread an exception nobody catches ends the game. The member runs on, and what
    /// it adds is taken away again after (<see cref="RetireAgain"/>; <see cref="Watch"/> sees to a mod that unloads later in
    /// the member).</summary>
    internal static void RequireAlive(ModContext? mod)
    {
        if (mod is not { Alive: false }) return;
        Refuse(mod);
        RetireAgain(mod);
    }

    /// <summary>Throws the refusal of an unloaded mod's call (<paramref name="why"/>), or returns for one from the mod's own
    /// thread (<see cref="RequireAlive"/>): the member then gives the answer a late call gets.</summary>
    internal static void Refuse(ModContext? mod, string why = "the mod is unloading")
    {
        if (!ModContext.FiledAsKilns(mod)) throw new InvalidOperationException(why);
    }

    /// <summary>How long after a mod's unload what its own thread's call still added goes the first time (tests set it).
    /// </summary>
    internal static TimeSpan RetireAgainAfter = TimeSpan.FromSeconds(1);

    /// <summary>How often: the wait doubles each time, so the last look comes about two minutes after the unload. The thread
    /// can stand still in the middle of the member for any time.</summary>
    internal const int RetireAgainTimes = 7;

    // The gone mods whose own thread may still be inside a member: when what it added goes next, the wait after that and how
    // many are left. Under Lock. Weak: what the call added holds the instance, so one that was collected left nothing, and
    // this never keeps a gone mod's code loaded.
    private static readonly List<(WeakReference<ModContext> Mod, long At, long Wait, int Left)> Again = [];
    private static IDisposable? _again;

    // On Kiln's own tick, not a timer's thread: that one could still run while the game and kiln.ui go down.
    private static void RetireAgain(ModContext mod)
    {
        var wait = (long)RetireAgainAfter.TotalMilliseconds;
        lock (Lock)
        {
            Again.RemoveAll(a => !a.Mod.TryGetTarget(out var m) || ReferenceEquals(m, mod));  // its waits start again
            Again.Add((new WeakReference<ModContext>(mod), Environment.TickCount64 + wait, wait * 2, RetireAgainTimes - 1));
            _again ??= ServiceTick.Add("kiln ui unload race", static (in TickInfo _) => RetireDue());
        }
    }

    private static void RetireDue()
    {
        List<ModContext>? due = null;
        lock (Lock)
        {
            var now = Environment.TickCount64;
            for (var i = Again.Count - 1; i >= 0; i--)
            {
                var a = Again[i];
                if (now < a.At) continue;
                var there = a.Mod.TryGetTarget(out var mod);
                if (there) (due ??= []).Add(mod!);
                if (there && a.Left > 0) Again[i] = (a.Mod, now + a.Wait, a.Wait * 2, a.Left - 1);
                else Again.RemoveAt(i);
            }
            if (Again.Count == 0)
            {
                _again?.Dispose();
                _again = null;
            }
        }
        if (due is null) return;
        foreach (var mod in due)
        {
            try { UiEngine.Retire(mod); }
            catch (Exception e) { UiEngine.Log(LogLevel.Warn, $"{mod.Info.Id}: clearing up after its unload: {e.Message}"); }
        }
    }

    /// <summary>Test hook: no gone mod waits for its later clean-ups any more.</summary>
    internal static void ForgetRetiredForTests()
    {
        lock (Lock)
        {
            Again.Clear();
            _again?.Dispose();
            _again = null;
        }
    }

    /// <summary>Retires what <paramref name="mod"/> holds in Kiln.Ui when it unloads (<see cref="UiEngine.Retire"/>). A gone
    /// mod gets no subscription (<see cref="ModContext.TryOnRetiring"/>): one that retired is retired again at once, for
    /// what its caller just added. Many members add only after this call: a mod that called from its own thread (it unloads on
    /// the tick thread, at any point of the member) is retired again a while after its unload too
    /// (<see cref="RetireAgain"/>).</summary>
    public static void Watch(ModContext? mod)
    {
        if (mod is null) return;
        var ownThread = ModContext.FiledAsKilns(mod);
        lock (Lock)
        {
            if (!Watched.Contains(mod) && mod.TryOnRetiring(() =>
                {
                    bool again;
                    lock (Lock)
                    {
                        Watched.Remove(mod);
                        again = OwnThread.Remove(mod);
                    }
                    UiEngine.Retire(mod);
                    if (again) RetireAgain(mod);
                }))
            {
                Watched.Add(mod);
                mod.UnloadStarting += () => UiEngine.HudUnloadStarting(mod);
            }
            if (ownThread && Watched.Contains(mod)) OwnThread.Add(mod);
        }
        if (!mod.Alive)
        {
            // It retired before this call or while it ran: what the caller added is taken away again.
            lock (Lock)
            {
                Watched.Remove(mod);
                OwnThread.Remove(mod);
            }
            UiEngine.Retire(mod);
            if (ownThread) RetireAgain(mod);
        }
    }

    /// <summary>Runs <paramref name="fn"/>(<paramref name="arg"/>) as <paramref name="mod"/>; false when it threw. In
    /// kiln.ui's frame the call is the mod's draw scope (UiNativeDrawScope, 0.2.0-dev.32.17): a Dear ImGui error in its
    /// drawing names the mod in kiln.log, and what it left open is ended when it returns or throws.
    /// Skipping a library during loading is not a draw fault. Pass <paramref name="requireRun"/> when
    /// the result must say whether the callback actually ran.</summary>
    public static bool Invoke<T>(ModContext? mod, Action<T> fn, T arg, string what, bool requireRun = false)
    {
        // a gone mod's code never runs: one that unloaded, or a boot author's whose OnBoot returned (its load context is
        // unloaded then; before 1.0 its callbacks still ran here). Logged once per mod and callback.
        if (ModContext.Skips(what, mod)) return false;
        using var admission = ModAttribution.Admit(mod);
        if (admission.Refused) return !requireRun;
        var prevMod = ModAttribution.Capture();
        var scope = 0UL;
        try
        {
            prevMod.SwitchToScheduled(mod);
            if (mod is not null) scope = UiNativeDrawScope.Begin(mod.Owner);
            fn(arg);
            return true;
        }
        catch (Exception e)
        {
            if (mod is not null)
            {
                mod.NotifyCallbackFault();
                mod.Log.Error(e, $"{what} threw");
            }
            else UiEngine.Log(LogLevel.Error, $"{what} threw: {e}");
            return false;
        }
        finally
        {
            try { UiNativeDrawScope.End(scope); }
            finally { prevMod.Restore(); }
        }
    }
}

internal static unsafe partial class UiEngine
{
    private static readonly object Lock = new();
    private static int _started;
    internal static volatile bool HudReady;
    private static UiWindow[] _windows = [];
    private static UiScreen[] _screens = [];
    private static readonly List<UiImage> Images = new();
    private static readonly List<UiCharacterPreview> Previews = new();
    private static readonly List<RenderTexture> Textures = new();
    private static readonly List<WorldFaceBatch> FaceBatches = new();
    internal static long ScreenOrder;
    private static HudLine[] _hud = [];
    private static (string ModId, Action<UiDraw> Draw, ModContext? Owner, Handle H)[] _configPages = [];
    private static readonly List<ToastItem> Toasts = new();
    internal static readonly OwnedList<Action<UiDraw>> FrameHandlers = new("Ui.Frame");
    private static readonly Dictionary<object, int> Faults = new(ReferenceEqualityComparer.Instance);
    private static readonly UiDraw Draw = new();
    private static uint _lastDemand = uint.MaxValue, _lastCapture = uint.MaxValue, _lastHover = uint.MaxValue;
    private static int _recounts;
    private static volatile string? _remapping;  // binding id waiting for "press a key"
    private static readonly KeyCapture ClassicCapture = new();
    private static volatile CaptureBox? _box;     // a "press a key" box outside the Keys page (ShroudForge shortcuts)
    private static bool _boxDrawn;                // ... drawn this frame
    private static volatile Tuple<string, long>? _boxEnded;  // the box a press last ended, and when
    private const string RemapBox = "keys\n";     // _boxEnded's id of a Keys page rebind: this and the binding's id
    private static bool _keysDrawn;               // the Keys tab was drawn this frame
    private static long _keysDrawnAtMs;           // ... and when it was drawn last
    private static bool _pageHost;      // this Kiln.Ui draws the Kiln menu inside the game's main menu (kiln.ui v4)

    public static void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "ui: " + text);

    /// <summary>The drawing context of the frames (render thread).</summary>
    internal static UiDraw DrawContext => Draw;

    public static void EnsureStarted()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0) return;
        // The first UI call can be a mod's (its OnLoad): what starts here (the look and graphics watchers, the ShroudForge and
        // sfi watchers, the notices' workers) is Kiln.Ui's own and runs for the session, so it starts without that mod's flow,
        // as the keys below are registered without the mod (CurrentMod null).
        using var noModFlow = ModAttribution.WithoutModFlow();
        if (!UiNative.Subscribe())
        {
            Log(LogLevel.Info, "kiln.ui is not available here (dedicated server, or no overlay on this build)");
            return;
        }
        if (UiNative.DrawingOffReason is { } reason) Log(LogLevel.Info, reason);
        else
        {
            HudLayouts.Load();  // preload the profile on startup, before a panel can be queried on the render thread
            HudReady = true;
            UiHudNativePanels.Start();  // autostart also serves native clients with no managed drawing callbacks
            GameHudParts.Startup();  // the game's HUD parts: kiln-core's edits cleared, the saved layouts applied from the tick
            PlayerBarEdits.Startup();  // the player's bars: the saved layout applied from the tick
        }
        PlayerLook.Start();  // the player's look of Kiln's UI (kiln.json "ui")
        UiLanguage.Start();  // the language of Kiln's own texts (kiln.json "ui.language"), handed to kiln.ui too
        GraphicsTools.Start();  // Kiln's own graphics tools (kiln.json "graphics"), handed to kiln.ui (0.2.0-dev.29.18)
        CommandIndexNetwork.Start();
        ChatCompletionNetwork.Start(); // optional kiln:chat completion protocol
        ChatLinesBridge.Start(); // #44 phase 2: kiln:chatlines' RichLines to kiln.ui's native renderer, its flags for Caps
        ChatLinesNetwork.Start(); // optional kiln:chatlines (rich lines, issue 44 phase 2; Caps from ChatLinesClient)
        ChatLineOverlay.Actions = ChatLineActionsOverlay.Instance; // #44 phase 3: clicks on Kiln lines reach ChatLineActions
        UiNative.ChatSearchEnable(); // Phase 1c: only a matching managed UI activates Ctrl+R capture
        OfflineChatBridge.Start();   // the game's own chat in an offline world: its lines to Kiln.Chat (lane chat-offline)
        KeyBindings.Load();
        var bindingOwner = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            var commands = KeyBindings.Register("kiln.commands", "None", CommandBrowser.OpenMenu, KilnText.T("menu.sections.commands"));
            KilnText.Changed += () => commands.Description = KilnText.T("menu.sections.commands");  // the Keys page in Kiln's language
            ChatLogKey.Register();  // #44 S4.2: the chat log panel's key in the chat field (default PageUp)
            HudArrange.RegisterKey();  // the HUD editor's arrange mode in play (kiln.hud, unbound until the player gives it a key)
            HudMouseKey.Register();
        }
        finally { ModContext.CurrentMod = bindingOwner; }
        ApplyMenuKey(KeyBindings.MenuKey);
        // the game page needs the layout calls (v3) for the page itself and v4 for the page state
        _pageHost = UiNative.DrawingOffReason == null && UiNative.T3 != null && GamePageHost.Claim();
        var page = _pageHost ? GamePageHost.Read() : null;
        Ui.Screens.Start();
        ModStartNotice.Start();  // at the main menu already (a client's mods load there): the notice of mods that did not start
        ModChangelogNotice.Start();  // ... and the same for "What's new" after a mod updates (ModChangelog.cs)
        PageMods.StartReloadWatch();  // refresh Installed Mods metadata and catalog snapshot after hot reloads
        RefusalNotice.Start();
        UrlPromptDialog.Start();  // Client.OpenUrl asks the player through Kiln's dialog from now on
        // the do-not-save notice of a kiln-sfi start (SfiNotice.cs)
        SfiSafetyNotice.Start();
        ShroudForgeMenu.Start();
        // every start prunes ended launches' sfi UI bridge folders once, on a worker
        SfiBridge.Start();
        ShroudForgeJoinedNotice.Start();  // a ShroudForge mod that changes blocks in a joined game: one toast a session
        GameMenuEntries.Start();  // Kiln's setting for mods' entries in the game's menus (kiln.ui v6)
        Recount();
        Log(LogLevel.Info, $"Kiln.Ui ready; Kiln menu on {KeyBindings.MenuKey}; game UI {(UiNative.HasGameUi && Ui.Screens.Available ? "on" : "off")}, " +
                           $"crafting menu extension {(UiNative.Craft != null ? "on" : "off")}, " +
                           $"Kiln menu in the game's main menu {(page is { Available: true } ? "on" : "off")}");
    }

    public static void ApplyMenuKey(KeyChord k)
    {
        if (UiNative.Available && !k.IsNone) UiNative.T->SetMenuKey(k.VirtualKey, (uint)k.Mods);
    }

    // ---- registry ----

    public static UiWindow AddWindow(UiWindow w)
    {
        try
        {
            UiModCalls.Watch(w.Owner);
            lock (Lock)
            {
                UiModCalls.RequireAlive(w.Owner);
                _windows = [.. _windows, w];
            }
        }
        catch
        {
            w.ReleaseId();  // never added: nothing holds its id
            throw;
        }
        Recount();
        return w;
    }

    public static void Remove(UiWindow w)
    {
        lock (Lock)
        {
            w.Disposed = true;
            _windows = _windows.Where(x => x != w).ToArray();
        }
        w.ReleaseId();
        Recount();
        w.EndShare();
    }

    public static UiScreen AddScreen(UiScreen s)
    {
        UiModCalls.Watch(s.Owner);
        lock (Lock)
        {
            UiModCalls.RequireAlive(s.Owner);
            _screens = [.. _screens, s];
        }
        Recount();
        return s;
    }

    public static void RemoveScreen(UiScreen s)
    {
        lock (Lock)
        {
            s.Disposed = true;
            _screens = _screens.Where(x => x != s).ToArray();
        }
        Recount();
    }

    public static IReadOnlyList<UiScreen> OpenScreens()
    {
        UiScreen[] ss;
        lock (Lock) ss = _screens;
        return ss.Where(s => s.IsOpen && !s.Disposed).OrderBy(s => s.OpenedAt).ToArray();
    }

    /// <summary>Settings' "Clear UI placement" ran for a mod (its remembered placements are gone, <see
    /// cref="UiPlacements.RemoveMod"/>): every remembering window or screen of it, open or closed, goes back to its options'
    /// place and size (a window without a Position: the viewport's centre) on the next frame it draws (now for an open one,
    /// at its next open for a closed one) and is not remembered again until the player moves or resizes it
    /// (<see cref="UiPlacer.ClearRemembered"/>), so neither the redraw behind the settings menu nor imgui.ini's place puts the
    /// cleared place straight back. Screens and windows that do not remember are left alone (nothing of them was kept).
    /// Any thread.</summary>
    internal static void ClearPlacementOfMod(string mod)
    {
        foreach (var w in Windows)
            if (!w.Disposed && w.Placer.Id is not null && w.Placer.Mod == mod) w.Placer.ClearRemembered();
        UiScreen[] ss;
        lock (Lock) ss = _screens;
        foreach (var s in ss)
            if (!s.Disposed && s.Placer.Id is not null && s.Placer.Mod == mod) s.Placer.ClearRemembered();
    }

    internal static void TrackPreview(UiCharacterPreview preview)
    {
        try
        {
            UiModCalls.Watch(preview.Owner);
            lock (Previews)
            {
                UiModCalls.RequireAlive(preview.Owner);
                Previews.RemoveAll(p => p.Disposed);
                Previews.Add(preview);
            }
        }
        catch
        {
            preview.Dispose(); // allocation raced owner retirement: never orphan the native handle
            throw;
        }
    }

    internal static void TrackTexture(RenderTexture texture)
    {
        try
        {
            UiModCalls.Watch(texture.Owner);
            lock (Textures)
            {
                UiModCalls.RequireAlive(texture.Owner);
                Textures.RemoveAll(t => t.Disposed);
                Textures.Add(texture);
            }
        }
        catch
        {
            texture.Dispose(); // allocation raced the owner's unload: never orphan the native texture
            throw;
        }
    }

    internal static void TrackFaces(WorldFaceBatch batch)
    {
        try
        {
            UiModCalls.Watch(batch.Owner);
            lock (FaceBatches)
            {
                UiModCalls.RequireAlive(batch.Owner);
                FaceBatches.RemoveAll(b => b.Disposed);
                FaceBatches.Add(batch);
            }
        }
        catch
        {
            batch.Dispose(); // creation raced the owner's unload: never orphan the native batch
            throw;
        }
    }

    public static void TrackImage(UiImage img)
    {
        try
        {
            UiModCalls.Watch(img.Owner);
            lock (Images)
            {
                UiModCalls.RequireAlive(img.Owner);
                Images.RemoveAll(i => i.Handle == 0);
                Images.Add(img);
            }
        }
        catch
        {
            // The native image has already been allocated; do not orphan it if unload won the race.
            img.Dispose();
            throw;
        }
    }

    public static HudLine AddHud(string id, HudAnchor anchor)
    {
        // a late call (code of a mod that unloaded): a line that is never listed, so it never shows (and never takes over
        // the line of that id the next load of the mod holds)
        if (!UiModCalls.TryCaller("Hud.Show", out var owner)) return new HudLine(id, anchor, null) { Disposed = true };
        HudLine line;
        lock (Lock)
        {
            UiModCalls.RequireAlive(owner);
            var existing = _hud.FirstOrDefault(h => h.Id == id);
            if (existing != null) return existing;
            UiModCalls.Watch(owner);
            UiModCalls.RequireAlive(owner);
            line = new HudLine(id, anchor, owner);
            _hud = [.. _hud, line];
        }
        Recount();
        return line;
    }

    /// <summary>The HUD lines in registration order, which is the order a box draws them in (tests).</summary>
    internal static HudLine[] HudLines()
    {
        lock (Lock) return _hud;
    }

    /// <summary>How many config pages are listed (tests).</summary>
    internal static int ConfigPageCount
    {
        get { lock (Lock) return _configPages.Length; }
    }

    public static HudLine? FindHud(string id)
    {
        lock (Lock) return _hud.FirstOrDefault(h => h.Id == id);
    }

    internal static void MoveHud(HudLine line, HudAnchor anchor)
    {
        lock (Lock)
        {
            if (line.CurrentAnchor == anchor) return;
            line.CurrentAnchor = anchor;
            // A subsequent registration may reuse this anchor before the next frame.
            HudPanels.SyncLines(_hud);
        }
    }

    public static void RemoveHud(HudLine l)
    {
        lock (Lock)
        {
            l.Disposed = true;
            _hud = _hud.Where(x => x != l).ToArray();
            HudPanels.SyncLines(_hud);
        }
        Recount();
    }

    public static void AddToast(string text, ToastKind kind, double seconds) => AddToast(text, kind, seconds, HudAnchor.BottomRight);

    /// <summary>A toast at <paramref name="at"/>: a corner, or the middle of the top edge (since 0.2.0-dev.31.34, the
    /// server notices' NoticePlace); every other anchor is the bottom right corner.</summary>
    internal static void AddToast(string text, ToastKind kind, double seconds, HudAnchor at) => AddToast(text, kind, seconds, at, false);

    /// <summary>A toast; <paramref name="dismiss"/>: one the player clicks away (no timer: <see cref="ToastItem.Dismiss"/>).
    /// An everyday toast past the eight shown pushes the oldest everyday one out, never one waiting to be clicked away.</summary>
    internal static void AddToast(string text, ToastKind kind, double seconds, HudAnchor at, bool dismiss)
    {
        if (at is not (HudAnchor.TopLeft or HudAnchor.TopCenter or HudAnchor.TopRight or HudAnchor.BottomLeft)) at = HudAnchor.BottomRight;
        lock (Toasts)
        {
            if (Toasts.Count >= 8 && Toasts.FindIndex(t => !t.Dismiss) is var oldest and >= 0) Toasts.RemoveAt(oldest);
            else if (Toasts.Count >= 8) Toasts.RemoveAt(0);
            Toasts.Add(new ToastItem(text, kind, Math.Clamp(seconds, 0.5, 60), at, DateTime.UtcNow, dismiss));
        }
        Recount();
    }

    /// <summary>The toasts now (tests).</summary>
    internal static ToastItem[] ToastsNow()
    {
        lock (Toasts) return Toasts.ToArray();
    }

    /// <summary>A game screen where the pointer is free (a menu): a left click anywhere there dismisses the toasts the player
    /// clicks away (the click still reaches the game). The play view (mouse look), loading, cinematics, the title, the credits
    /// and the chat are not: there only a click on the toast itself does (pure: tests). Kiln.Ui's screen reading (Ui.Screens,
    /// the game's HUD screen and UI state); a build whose screens Kiln does not read says None: no click anywhere dismisses.</summary>
    internal static bool PointerFree(ScreenKind k) => k is ScreenKind.MainMenu or ScreenKind.PauseMenu or ScreenKind.Settings or
        ScreenKind.Inventory or ScreenKind.Map or ScreenKind.Journal or ScreenKind.Character or ScreenKind.Crafting or
        ScreenKind.SkillTree or ScreenKind.Storage or ScreenKind.Dialog or ScreenKind.Other;

    /// <summary>This frame dismisses the toasts the player clicks away (pure: tests): the Kiln menu is open (the full list is
    /// there), or a left click went down on a screen where the pointer is free. A click on the toast itself is the look's
    /// (kiln.ui.chrome's KILN_UI_TOAST_CLICKED, or the fallback's own rectangle).</summary>
    internal static bool DismissesToasts(bool menuOpen, bool pressed, ScreenKind screen) => menuOpen || (pressed && PointerFree(screen));

    /// <summary>Dismisses every toast the player clicks away (they leave from <paramref name="now"/>); how many were.</summary>
    internal static int DismissToasts(DateTime now)
    {
        var n = 0;
        lock (Toasts)
            foreach (var t in Toasts)
                if (t.DismissAt(now)) n++;
        return n;
    }

    private static bool _leftWasHeld, _leftPressed;

    /// <summary>The toasts' rules of one frame (render thread): the Kiln menu open, or a left press (only seen: the game gets
    /// it) on a screen with a free pointer. <paramref name="leftHeld"/>: the left button held now (UiDraw.ButtonHeld).</summary>
    internal static void ToastFrame(bool menuOpen, bool leftHeld, ScreenKind screen, DateTime now)
    {
        var pressed = _leftPressed = leftHeld && !_leftWasHeld;
        _leftWasHeld = leftHeld;
        if (DismissesToasts(menuOpen, pressed, screen) && DismissToasts(now) > 0) Recount();
    }

    /// <summary>How many things capture the player's input now: open interactive windows and screens. Toasts never do
    /// (Recount; tests).</summary>
    internal static uint CaptureWanted()
    {
        uint n;
        lock (Lock) n = (uint)(_windows.Count(w => w.Open && w.Options.Interactive) + _screens.Count(s => s.IsOpen && !s.Disposed));
        return n + Ui.Crafting.FocusCapture + EquipmentPanel.Capture + EquipmentBoxes.Capture;  // a crafting panel given the keyboard and the controller (UiPanelFocus.cs)
    }

    /// <summary>Drops every toast (the UI preview between its plates).</summary>
    internal static void ClearToasts()
    {
        lock (Toasts) Toasts.Clear();
        Recount();
    }

    public sealed class Handle(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    public static IDisposable AddConfigPage(string modId, Action<UiDraw> draw)
    {
        if (!UiModCalls.TryCaller("Ui.AddConfigPage", draw, out var owner)) return UiModCalls.Nothing();  // a late call adds nothing
        UiModCalls.Watch(owner);
        Handle? h = null;
        h = new Handle(() =>
        {
            lock (Lock) _configPages = _configPages.Where(p => p.H != h).ToArray();
        });
        lock (Lock)
        {
            UiModCalls.RequireAlive(owner);
            _configPages = [.. _configPages, (modId, draw, owner, h)];
        }
        return h;
    }

    internal static string? HudUnloadStarting(ModContext mod)
    {
        GameHudPlayHide.RemoveOwnedBy(mod);
        lock (Lock)
            if (_hud.Length > 0) HudPanels.SyncLines(_hud);
        return HudPanels.UnloadStarting(mod);
    }

    public static void Retire(ModContext mod)
    {
        HudPanels.Retire(mod);
        lock (Lock)
        {
            foreach (var w in _windows.Where(w => ReferenceEquals(w.Owner, mod)))
            {
                w.Disposed = true;
                w.ReleaseId();  // a reloaded mod's windows find their saved places again
            }
            _windows = _windows.Where(w => !ReferenceEquals(w.Owner, mod)).ToArray();
            _hud = _hud.Where(h => !ReferenceEquals(h.Owner, mod)).ToArray();
            HudPanels.SyncLines(_hud);
            _configPages = _configPages.Where(p => !ReferenceEquals(p.Owner, mod)).ToArray();
            foreach (var s in _screens.Where(s => ReferenceEquals(s.Owner, mod))) s.Disposed = true;
            _screens = _screens.Where(s => !ReferenceEquals(s.Owner, mod)).ToArray();
            foreach (var k in Faults.Keys.ToList()) Faults.Remove(k);
        }
        UiImage[] imgs;
        lock (Images)
        {
            imgs = Images.Where(i => ReferenceEquals(i.Owner, mod)).ToArray();
            Images.RemoveAll(i => ReferenceEquals(i.Owner, mod));
        }
        foreach (var i in imgs) i.Dispose();
        SettingPreviewStore.Retire(mod);
        UiCharacterPreview[] previews;
        lock (Previews)
        {
            previews = Previews.Where(p => ReferenceEquals(p.Owner, mod)).ToArray();
            Previews.RemoveAll(p => ReferenceEquals(p.Owner, mod));
        }
        foreach (var p in previews) p.Dispose();
        RenderTexture[] textures;
        lock (Textures)
        {
            textures = Textures.Where(t => ReferenceEquals(t.Owner, mod)).ToArray();
            Textures.RemoveAll(t => ReferenceEquals(t.Owner, mod));
        }
        foreach (var t in textures) t.Dispose();
        WorldFaceBatch[] faceBatches;
        lock (FaceBatches)
        {
            faceBatches = FaceBatches.Where(b => ReferenceEquals(b.Owner, mod)).ToArray();
            FaceBatches.RemoveAll(b => ReferenceEquals(b.Owner, mod));
        }
        foreach (var b in faceBatches) b.Dispose();
        SceneSurfaces.Retire(mod);  // its scene surfaces end; its surface overrides go (0.2.0-dev.33.3)
        UiWheel.RemoveOwnedBy(mod);
        UiThemes.RemoveOwnedBy(mod);
        Ui.Menus.RemoveOwnedBy(mod);
        Ui.Screens.RemoveOwnedBy(mod);
        Ui.Crafting.RemoveOwnedBy(mod);
        UiInventoryScreens.RemoveOwnedBy(mod);
        UiConfirm.RemoveOwnedBy(mod);  // its questions come off the game's screen, their tasks canceled
        UiEntityScreens.RemoveOwnedBy(mod);  // its requests cancelled, their tasks canceled
        UiEntityNav.RemoveOwnedBy(mod);  // its navigation session ends: the game's own bar is back at the next UI frame
        GameHintsRuntime.RemoveOwnedBy(mod);  // its entries leave the game's key-hint bar on the next UI frame
        GameCompassRuntime.RemoveOwnedBy(mod);  // its marks leave the game's compass
        GameHudParts.RemoveOwnedBy(mod);  // its hide handles release: the parts it hid are back at the next UI frame
        GameHudPlayHide.RemoveOwnedBy(mod);  // its whole play-display holds release immediately
        GameScreenRowsRuntime.RemoveOwnedBy(mod);  // its rows leave the game's screens (kiln-core drops its owner's too)
        DamageNumbersRuntime.RemoveOwnedBy(mod);   // its handlers and global hide leave damage numbers
        EnemyBarsRuntime.RemoveOwnedBy(mod);       // its global/per-entity enemy bar hides clear
        PlayerBarsRuntime.RemoveOwnedBy(mod);      // its player bar tick spacings clear
        ShieldBarsRuntime.RemoveOwnedBy(mod);      // its shields leave the health bars
        NativeUiRuntime.RemoveOwnedBy(mod);        // its native UI passes and recorded lists leave the game's UI
        KeyBindings.RemoveOwnedBy(mod);
        KeyInput.RemoveOwnedBy(mod);
        FrameHandlers.RemoveOwnedBy(mod);
        HudMouseKey.Changed.RemoveOwnedBy(mod);
        UiLayouts.Applied.RemoveOwnedBy(mod);
        HudMouseKey.PanelClosed();
        Recount();
        UiPlacements.Flush();  // a remembered placement changed under a second ago is not lost with the unload (or the game's quit)
        HudLayouts.Flush();
        UiLayouts.Flush();
        PlayerLook.FlushSave();  // nor a change of Settings > Kiln or Graphics that waits for its half second (kiln.json)
        GraphicsTools.FlushSave();
    }

    /// <summary>Tells the native overlay how much there is to draw and whether input must be captured.</summary>
    public static void Recount()
    {
        if (!UiNative.Available) return;
        // One publisher, with no lock across a host call. An editor can unload while the previous
        // demand is on its way to the overlay. Coalesce concurrent changes into another fresh pass.
        if (Interlocked.Increment(ref _recounts) != 1) return;
        try
        {
            do
            {
                Interlocked.Exchange(ref _recounts, 1);
                PublishCounts();
            } while (Interlocked.Decrement(ref _recounts) != 0);
        }
        catch
        {
            Interlocked.Exchange(ref _recounts, 0);
            throw;
        }
    }

    private static void PublishCounts()
    {
        uint demand, capture;
        int screens;
        lock (Lock)
        {
            screens = _screens.Count(s => s.IsOpen && !s.Disposed);
            demand = (uint)(_hud.Length + _windows.Count(w => w.Open) + screens);
        }
        capture = CaptureWanted();
        lock (Toasts) demand += (uint)Toasts.Count;
        demand += (uint)FrameHandlers.Count;
        if (HudPanels.Arranging) demand++;
        demand += GameHudParts.Demand;  // a mod reads the game's HUD parts: frames measure the display for their pixel rectangles
        demand += SfiSafetyNotice.Demand;
        // kiln.screen's backdrop, asked for by Kiln.Ui: one more frame after the last window or the menu closes, which lets go of it
        // (kiln.ui draws no frame without demand, and the backdrop would stay on the world with nothing open)
        if (UiBackdrop.Holding) demand++;
        demand += KilnShell.Demand;  // the shell's closing motion, and its re-open after kiln.ui closed the menu on Escape
        demand += ConfirmPanel.Demand;  // a question held by Kiln's confirmation: a frame answers it when its surface is gone
        if (CommandBrowser.Pending.Active) demand++;
        var overlay = EquipmentOverlayHost.Demand;
        demand += overlay + EquipmentPanel.Demand + EquipmentBoxes.Demand + (uint)(Ui.Crafting.VisiblePanels + UiInventoryScreens.VisiblePanels);
        var hover = overlay + EquipmentPanel.Demand + EquipmentBoxes.Demand + (uint)(Ui.Crafting.InteractivePanels + UiInventoryScreens.InteractivePanels);
        if (hover != _lastHover && UiNative.HasGameUi)
        {
            _lastHover = hover;
            UiNative.PanelHover(hover);  // with the chat panels' part of this frame (UiNative.ChatHover)
        }
        if (demand != _lastDemand)
        {
            _lastDemand = demand;
            UiNative.T->SetDemand(demand);
        }
        if (capture != _lastCapture)
        {
            _lastCapture = capture;
            UiNative.T->SetCapture(capture);
        }
    }

    // True: the caller stops calling it. A callback of a gone mod (a boot author's after its OnBoot, whose registrations stay)
    // did not throw: UiModCalls.Invoke skipped it and logged that, and it will never run again.
    internal static bool Fault(object key, ModContext? owner, string what)
    {
        if (owner is { Gone: true }) return true;
        lock (Lock)
        {
            Faults.TryGetValue(key, out var n);
            Faults[key] = ++n;
            if (n < 5) return false;
        }
        Log(LogLevel.Warn, $"{what} ({owner?.Info.Id ?? "kiln"}) threw 5 times: disabled");
        return true;
    }

    // ---- render thread ----

    public static void Frame(in UiNative.Frame f)
    {
        Draw.Frame = f;
        var ui = Draw;
        KilnLook.BeginFrame();  // the player's palette for Kiln's own pages
        UiWindowChrome.Frame();  // the game look's scale switch, handed to kiln.ui (UiWindowChrome.cs)
        UiLanguage.Frame();     // Kiln's own texts follow the game's language (setting auto)
        while (ModStartNotice.NextPackageNotice() is { } packageNotice) AddToast(packageNotice, ToastKind.Warning, 12, HudAnchor.BottomRight, dismiss: true);
        var screen = HudPanels.PlanFrame(f);
        // the Kiln menu: inside the game's main menu (the game page), or the full-display mod manager over the game; an
        // older kiln.ui without the layout calls keeps the small window
        var page = _pageHost ? GamePageHost.Read() ?? default : default;
        var host = MenuHosts.Choose(f.MenuOpen != 0, page);
        var hideKiln = GameHudPlayHide.ShouldHideKilnOverlay(screen, host);
        if (!hideKiln) RenderDispatch.Frame(ui, screen);  // RenderFrameEvent handlers (they draw on the background list, under everything below)
        HudPanels.DrawPreviews(ui);
        ToastFrame(host != MenuHost.None, ui.ButtonHeld(UiMouseButton.Left), screen.Kind, DateTime.UtcNow);
        // the world behind Kiln's menu and windows, before anything is drawn; the shell draws full-screen for every way in (its closing
        // motion included), so it asks for the backdrop over the game page too, but not over the game's error popup there
        UiBackdrop.Frame(WantsBackdrop(host, KilnShell.Usable(ui) && KilnShell.AsksBackdrop(host, page, KilnShell.Visible)));
        // the command browser asks the server only while it is on screen: the shell's Commands section, or the old page's tab
        CommandBrowser.Update(CommandBrowser.Shown(KilnShell.Usable(ui), f.MenuOpen != 0, page.IsShown));
        ShroudlinkMenu.BeginFrame();
        var menuCompleted = false;
        try
        {
            // the redesign's full-screen shell for every way in (KilnShell.cs); the hosts below on an older kiln.ui
            if (KilnShell.Usable(ui)) KilnShell.Frame(ui, host, page);
            else switch (host)
            {
                case MenuHost.GamePage:
                    GamePageHost.Draw(ui, page);
                    break;
                case MenuHost.Standalone:
                    GamePageHost.NotShown();
                    if (ui.HasLayout) ModManagerHost.Draw(ui);
                    else Menu(ui);
                    break;
                default:
                    GamePageHost.NotShown();
                    break;
            }
            menuCompleted = true;
        }
        finally
        {
            ShroudlinkMenu.EndFrame(menuCompleted);
            EndMenuFrame();
        }
        UiWindow[] windows;
        HudLine[] hud;
        lock (Lock)
        {
            windows = _windows;
            hud = _hud;
        }
        DrawWindows(ui, windows, hideNonInteractive: hideKiln);
        Ui.Crafting.DrawPanels(ui);
        EquipmentPanel.Draw(ui);
        EquipmentBoxes.Draw(ui);  // the same slots as boxes on the Character page, while the Equipment Manager is on
        EquipmentOverlay.Draw(ui);
        UiInventoryScreens.Draw(ui);  // panels beside the game's backpack and chest screens
        try
        {
            ChatLogPanel.Draw(ui); // #44 S4.2: the chat log over the focused chat field (first: the others stand aside while open)
            ChatCompletionPanel.Draw(ui); // non-focusable suggestions over native HUD/Social chat
            ChatSearchPanel.Draw(ui); // Ctrl+R history query and matches; native chat retains edit focus
            ChatActionPopup.Draw(ui); // #44 phase 3: a chat line's choices (ChatLineActions), shown while it is hovered, open
                                      // with the keys once clicked; before the overlay, which leaves the mouse to the list
            ChatLineOverlay.Draw(ui); // clickable Kiln lines in the game's chat: highlight, their choices, the mouse over them only
        }
        finally
        {
            UiNative.ChatHoverFrameEnd(); // the chat panels' mouse capture, decided once for the frame (UiNative.ChatHover)
        }
        // During arrangement the editor's screen can use the measured line boxes and draw over them.
        var earlyLines = HudPanels.Arranging;
        if (earlyLines)
        {
            var looks = ui.LookDepth;
            ui.PushStyleRaw(UiStyle.Player);
            try { DrawHud(ui, hud, screen); }
            finally { ui.RestoreLooks(looks); }
        }
        DrawScreens(ui);
        ConfirmPanel.Frame(ui);  // which Kiln surface shows confirmations; the panel over a full-screen screen (ConfirmPanel.cs)
        if (!hideKiln)
        {
            foreach (var (h, owner) in FrameHandlers.Snapshot())
            {
                var looks = ui.LookDepth;
                if (!UiModCalls.Invoke(owner, h, ui, "Ui.Frame handler") && Fault(h, owner, "a frame handler")) FrameHandlers.Remove(h);
                ui.RestoreLooks(looks);  // a look the handler left on never reaches the next one
            }
        }
        var hudLooks = ui.LookDepth;
        ui.PushStyleRaw(UiStyle.Player);  // Kiln's HUD lines and toasts: the player's look and its font
        try
        {
            if (!earlyLines && !hideKiln) DrawHud(ui, hud, screen);
            DrawToasts(ui, hideEveryday: hideKiln);
            SfiSafetyNotice.Draw(ui);  // the do-not-save banner and footer line (only in a kiln-sfi start with warnings)
        }
        finally
        {
            ui.RestoreLooks(hudLooks);
        }
    }

    private static void SetRemapping(string? id)
    {
        if (_remapping is not null) ClassicCapture.Cancel();
        _remapping = id;
        // a question goes with a new rebind; dropped after the rebind is armed, so that a press the old one took on the window
        // thread just now either sees the new rebind and drops its own question (AskInTab), or has asked already and is dropped here
        if (id is not null) _tabAsked = null;
    }

    /// <summary>A key pressed for an action in the Keys tab, until the player answers in its row (the Keys page's question,
    /// PageKeys, #335): the key the action had on that device then, and the new one.</summary>
    private sealed record TabKeyChange(string Id, KeyChord Old, KeyChord New);

    private static volatile TabKeyChange? _tabAsked;  // set by the window thread's press, answered and dropped by the render thread

    private static KeyChord KeyOn(KeySlots keys, bool pad) => pad ? keys.Pad : keys.Keyboard;

    // The pressed key as a question (window thread); nothing for the same key again. A key the action can't have is refused now,
    // with its reason. A rebind armed meanwhile (the player clicked a key in the tab again) asks nothing: the exchange is a full
    // fence, so either the new rebind is seen here, or SetRemapping's drop of the question comes after (as PageKeys.Ask). One
    // armed or ended before the press ended its own rebind is Key's (it then never asks).
    private static void AskInTab(string id, KeyChord chord)
    {
        if (KeyBindings.Refuses(id, chord))
        {
            RemapTo(id, chord);
            return;
        }
        var old = id == KeyBindings.MenuId ? KeyBindings.MenuKey : KeyBindings.Find(id) is { } b ? KeyOn(b.Keys, chord.IsPad) : chord;
        if (old == chord) return;
        var q = new TabKeyChange(id, old, chord);
        Interlocked.Exchange(ref _tabAsked, q);
        if (_remapping is not null) Interlocked.CompareExchange(ref _tabAsked, null, q);
    }

    /// <summary>The player's answer in the action's row: <paramref name="change"/> takes the new key, else the old one stays.</summary>
    internal static void AnswerInTab(bool change)
    {
        if (Interlocked.Exchange(ref _tabAsked, null) is { } q && change) RemapTo(q.Id, q.New);
    }

    // The answer to the question the row drew (only that one, not one asked since)
    private static void AnswerInTab(bool change, TabKeyChange shown)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _tabAsked, null, shown), shown) && change) RemapTo(shown.Id, shown.New);
    }

    /// <summary>A rebind armed in the Keys tab lasts only while the tab is drawn: kiln.ui closes the menu on Escape
    /// before Kiln.Ui sees the key, and another section or a closed menu must not take the next key.</summary>
    internal static void EndMenuFrame()
    {
        if (!_keysDrawn)
        {
            SetRemapping(null);
            _tabAsked = null;
        }
        _keysDrawn = false;
        if (!_boxDrawn) _box = null;
        _boxDrawn = false;
    }

    /// <summary>What a capture box did with a press.</summary>
    internal enum CaptureResult
    {
        /// <summary>Taken (saved, cleared or cancelled): the box closes, the press stays out of the game.</summary>
        Done,
        /// <summary>Refused with a reason the box shows: it keeps waiting, the press stays out of the game.</summary>
        Refused,
        /// <summary>Refused, and the press goes on as if the box were not there (a wheel notch scrolls the page): it keeps
        /// waiting.</summary>
        Pass,
    }

    /// <summary>A "press a key" box other than the Keys page's (a ShroudForge mod's shortcut, 0.2.0-dev.31.18): while it is
    /// armed and drawn, the first press (a key with Ctrl, Shift or Alt held, the middle or a side mouse button, a wheel
    /// notch, a controller button) goes to <paramref name="Take"/> on the window thread, never to the game nor to a key
    /// binding. Like the Keys page's: the box lasts only while it is drawn (Escape closes the Kiln menu inside kiln.ui,
    /// and another section or a closed menu drops it); a lone Ctrl, Shift or Alt waits for the key it goes with.</summary>
    internal sealed record CaptureBox(string Id, Func<uint, uint, KeyMods, bool, int, bool, CaptureResult> Take)
    {
        public bool Edges { get; } = true;

        public CaptureBox(string id, Func<uint, uint, KeyMods, CaptureResult> take)
            : this(id, (vk, scan, mods, _, _, _) => take(vk, scan, mods)) => Edges = false;
    }

    /// <summary>Arms <paramref name="box"/> (null: none); the box's page must call <see cref="CaptureDrawn"/> each frame.</summary>
    internal static void ArmCapture(CaptureBox? box)
    {
        SetRemapping(null);
        _box = box;
        _boxDrawn = box is not null;
    }

    /// <summary>The id of the armed capture box, or null.</summary>
    internal static string? CaptureId => _box?.Id;

    /// <summary>Tests: no capture box armed, no rebind waiting, and no press that just ended one (CaptureJustEnded's 300 ms).</summary>
    internal static void ResetCaptureForTests()
    {
        SetRemapping(null);
        _tabAsked = null;
        _keysDrawn = false;  // a test that drew the Keys page without the frame's end (KeyRemapTests reads the next frame)
        _box = null;
        _boxDrawn = false;
        _boxEnded = null;
        TabStepForTests = null;
    }

    /// <summary>Tests: runs on the window thread's press in the Keys tab after its capture took the key and before the press
    /// ends its rebind, so a test can put the render thread's click on a key exactly there.</summary>
    internal static Action? TabStepForTests;

    /// <summary>Tests: the press that ended a box is long ago (CaptureJustEnded's 300 ms).</summary>
    internal static void ForgetCaptureEndForTests() => _boxEnded = null;

    /// <summary>A "press a key" waits (the Keys tab's rebind or a capture box): its key, Escape and B are its own (the Kiln
    /// shell's pages hold the keys meanwhile, so the press that ends it is not also Back).</summary>
    internal static bool WaitsForKey => _remapping is not null || _box is not null;

    /// <summary>The armed box <paramref name="id"/> was drawn this frame.</summary>
    internal static void CaptureDrawn(string id)
    {
        if (_box?.Id == id) _boxDrawn = true;
    }

    /// <summary>A press ended box <paramref name="id"/> within the last <paramref name="ms"/>: ImGui still gets that key (Enter
    /// or Space on the box's own button would arm it again).</summary>
    internal static bool CaptureJustEnded(string id, int ms = 300) =>
        _boxEnded is { } e && e.Item1 == id && Environment.TickCount64 - e.Item2 < ms;

    /// <summary>A press ended a box whose id starts with <paramref name="prefix"/> within the last <paramref name="ms"/>.</summary>
    internal static bool CaptureJustEndedFor(string prefix, int ms = 300) =>
        _boxEnded is { } e && e.Item1.StartsWith(prefix, StringComparison.Ordinal) && Environment.TickCount64 - e.Item2 < ms;

    /// <summary>The registered windows (any thread; a snapshot).</summary>
    internal static UiWindow[] Windows
    {
        get { lock (Lock) return _windows; }
    }

    /// <summary>The window another mod may dock to under (<paramref name="mod"/>, <paramref name="id"/>): the first one of
    /// that mod with that placement id (or title) and <see cref="UiWindowOptions.AcceptDock"/>, not removed; else null.</summary>
    internal static UiWindow? FindDockable(string mod, string id)
    {
        foreach (var w in Windows)
            if (!w.Disposed && w.Options.AcceptDock && w.DockKey == id && w.OwnerId == mod) return w;
        return null;
    }

    /// <summary>The window 33.x would have found under ("kiln", <paramref name="id"/>): the first one a live mod made with no mod
    /// on the thread (<see cref="UiWindow.FiledAsKilns"/>) that accepts docks, not removed; else null.</summary>
    internal static UiWindow? FindDockableFiledAsKilns(string id)
    {
        foreach (var w in Windows)
            if (!w.Disposed && w.FiledAsKilns && w.Options.AcceptDock && w.DockKey == id) return w;
        return null;
    }

    /// <summary>The open windows of this frame, in their docking order (UiDock.cs): each group of docked windows from
    /// the one that leads it this frame, every other window in its own order as before.</summary>
    internal static void DrawWindows(UiDraw ui) => DrawWindows(ui, Windows, hideNonInteractive: false);

    private static void DrawWindows(UiDraw ui, UiWindow[] windows, bool hideNonInteractive)
    {
        var open = hideNonInteractive
            ? windows.Where(static w => w.Open && !w.Disposed && (w.Options.Interactive || w.InputShare is { Panel: true })).ToArray()
            : windows.Where(static w => w.Open && !w.Disposed).ToArray();
        if (open.Length == 0) return;
        var frame = UiDockFrame.Plan(open, UiViewport.Of(ui), ui.HeldMods, UiDocking.Live, UiDocking.Clock());
        try
        {
            foreach (var w in frame.Order)
                if (w.Open && !w.Disposed) DrawWindow(ui, w, frame);
        }
        finally
        {
            frame.Finish();
        }
    }

    internal static void DrawWindow(UiDraw ui, UiWindow w) => DrawWindow(ui, w, null);

    private static void DrawWindow(UiDraw ui, UiWindow w, UiDockFrame? dock)
    {
        var o = w.Options;
        var looks = ui.LookDepth;
#pragma warning disable KILNX033 // the redesign's option
        var classic = o.ClassicLook;
#pragma warning restore KILNX033
        ui.PushWindowLook(o.Theme, o.Style, w.Owner, classic);  // the player's look unless the mod chose its own (first: Ui.Scale is the look's)
        var vp = UiViewport.Of(ui);
        if (w.Placer.WaitForViewport(vp, o))
        {
            ui.RestoreLooks(looks);
            return;
        }
        // the options (on first use, FirstUseEver; a remembering window's whenever it appears, and once more after "Clear UI
        // placement"), a remembered placement when it appears, MoveTo / Resize once (UiPlacement.cs; what the player can't
        // change comes from the mod whenever it appears), then its dock: placed beside the window it docks to, or its group
        // kept inside the viewport (UiDock.cs)
        // NewFrame has already applied the player's drag. A pending correction must yield to it or a held grip.
        var playerPlacing = w.Placer.ClampReady && UiDocking.Live(w) is { Moving: true } or { Resizing: true };
        var plan = w.Placer.PlanWindow(vp, o, playerPlacing);
        if (dock != null) plan = dock.Place(w, plan);
        plan.Apply(ui);
        var chrome = UiWindowChrome.Wears(o.Theme, o.Style, w.Owner, classic);  // the game look's frame and title row (UiWindowChrome.cs)
        if (o.BackgroundAlpha is { } a && !chrome) ui.NextWindowAlpha(a);
        uint flags = 0;
        if (o.AutoResize) flags |= ImGuiFlags.AlwaysAutoResize;
        if (!o.TitleBar) flags |= ImGuiFlags.NoTitleBar;
        // these stop the player only: Kiln's own placing (MoveTo, Resize, docking) is not held by them
        if (!o.Movable) flags |= ImGuiFlags.NoMove;
        if (!o.Resizable) flags |= ImGuiFlags.NoResize;
        // no mouse, no keyboard or pad focus: unless something captures, or the window holds a panel share (GameInput.Share)
        if (!o.Interactive && !ui.Capturing)
        {
            if (o.HudMouse && HudMouseKey.AcceptsInput(w))
            {
                if (HudMouseKey.TakeFocus()) ui.FocusNextWindow();
            }
            else if (w.InputShare is not { Panel: true }) flags |= ImGuiFlags.NoInputs;
        }
        var open = true;
        bool shown;
        var titles = w.Titles;  // one title for the whole frame (UiWindow.Title / TitleNote may change it on any thread)
        if (chrome)
        {
            shown = UiWindowChrome.Begin(titles.Key, UiWindowChrome.Caption(titles.Title), flags, o.TitleBar, (flags & ImGuiFlags.NoMouseInputs) == 0,
                UiWindowChrome.PanelAlpha(o.BackgroundAlpha, o.Style), out var closed, UiWindowChrome.MarkOf(w), titles.Note);
            if (closed) open = false;
        }
        else shown = ui.BeginWindow(titles.Key, ref open, flags);
        var (rx, ry, rw, rh) = ui.WindowRect;
        w.Placer.Drawn(vp, rx, ry, rw, rh, shown, dock?.KeepsPosition(w) ?? false, o.AutoResize, o.Movable, o.Resizable);
        dock?.Drawn(w, rx, ry, rw, rh);
        if (shown)
        {
            var inner = ui.LookDepth;
            ui.ClassicHere = classic;  // its own ui.Look calls: the classic look too
            var windowWas = ui.CurrentWindow;
            ui.CurrentWindow = w;
            var contentWas = UiWindowChrome.ContentScale;
            UiWindowChrome.ContentScale = w.ContentScale;  // Ui.Scale, the widgets' units and styled text inside: this window's, and only inside
            try
            {
                if (!UiModCalls.Invoke(w.Owner, w.Draw, ui, $"window '{titles.Title}'") && Fault(w, w.Owner, $"window '{titles.Title}'"))
                    w.SetOpenFromUi(false);
            }
            finally
            {
                ui.CurrentWindow = windowWas;
                UiWindowChrome.ContentScale = contentWas;
            }
            ui.ClassicHere = false;
            ui.RestoreLooks(inner);  // a look the callback left on goes before the window ends
            if (o.HudMouse && !o.Interactive && !ui.Capturing && open && w.Open && !w.Disposed)
                HudMouseKey.DrawHint(ui, rx, ry, rw, rh);
        }
        if (chrome) UiWindowChrome.End();
        else ui.EndWindow();
        ui.RestoreLooks(looks);
        if (!open) w.SetOpenFromUi(false);
    }

    /// <summary>Kiln's menu over the game (the stand-alone host, or the shell for any way in: <paramref name="shell"/>), a screen that
    /// dims its background or a window that takes input is open: the world behind is calmed (UiBackdrop).</summary>
    internal static bool WantsBackdrop(MenuHost host, bool shell = false)
    {
        if (shell || host == MenuHost.Standalone) return true;
        lock (Lock) return UiBackdrop.Wanted(_windows, _screens);
    }

    internal static void DrawScreens(UiDraw ui)
    {
        UiScreen[] ss;
        lock (Lock) ss = _screens;
        var open = ss.Where(s => s.IsOpen && !s.Disposed).OrderBy(s => s.OpenedAt).ToArray();
        if (open.Length == 0) return;
        // Kiln's plain layer where the backdrop is not drawn (UiBackdrop.FlatDim), and always behind a screen of a mod made before the
        // backdrop that dims its background (as it was made)
        if (open.Any(s => s.Options.DimBackground && (UiBackdrop.FlatDim || UiBackdrop.KeepsOwnDim(s))))
        {
            // a full-screen, input-less window behind the screens, in the player's look (lighter when it is translucent)
            ui.NextWindowPos(0, 0, 1);
            ui.NextWindowSize(ui.Width, ui.Height, 1);
            ui.NextWindowAlpha((open.Length == 1 && EquipmentManager.Owns(open[0]) ? .14f : .45f) * GameColors.Backdrop);
            const uint dim = ImGuiFlags.NoTitleBar | ImGuiFlags.NoResize | ImGuiFlags.NoMove | ImGuiFlags.NoScrollbar | ImGuiFlags.NoCollapse |
                             ImGuiFlags.NoInputs | ImGuiFlags.NoFocusOnAppearing | ImGuiFlags.NoBringToFrontOnFocus;
            ui.PushStyleRaw(UiStyle.Player);
            if (ui.BeginWindowNoClose("###kiln.screens.dim", dim)) { }
            ui.EndWindow();
            ui.PopStyleRaw();
        }
        foreach (var s in open)
        {
            var o = s.Options;
            var looks = ui.LookDepth;
#pragma warning disable KILNX033 // the redesign's option
            var classic = o.ClassicLook;
#pragma warning restore KILNX033
            ui.PushWindowLook(o.Theme, o.Style, s.Owner, classic);  // an older mod's screen keeps the classic look (UiWindowChrome.cs)
            if (o.FullScreen)
            {
                ui.NextWindowPos(0, 0, 1);
                ui.NextWindowSize(ui.Width, ui.Height, 1);
            }
            else
            {
                // centred (or at Position) at its size whenever it appears, a remembered placement over that, MoveTo /
                // Resize once over both (UiPlacement.cs)
                s.Placer.PlanScreen(UiViewport.Of(ui), o).Apply(ui);
            }
            if (s.FocusNext)
            {
                s.FocusNext = false;
                ui.FocusNextWindow();
            }
            uint flags = ImGuiFlags.NoCollapse;
            if (!o.Resizable) flags |= ImGuiFlags.NoResize;
            if (!o.TitleBar) flags |= ImGuiFlags.NoTitleBar;
            if (o.FullScreen) flags |= ImGuiFlags.NoTitleBar | ImGuiFlags.NoResize | ImGuiFlags.NoMove | ImGuiFlags.NoSavedSettings;
            if (EquipmentManager.Owns(s)) flags |= ImGuiFlags.NoBackground;
            var keep = true;
            ui.CurrentScreen = s;
            var chrome = !o.FullScreen && UiWindowChrome.Wears(o.Theme, o.Style, s.Owner, classic);  // the game look's frame (UiWindowChrome.cs)
            bool visible;
            if (chrome)
            {
                visible = UiWindowChrome.Begin($"{s.Title}{s.Id}", UiWindowChrome.Caption(s.Title.ToString()), flags, o.TitleBar, o.CloseButton,
                    UiWindowChrome.PanelAlpha(null, o.Style), out var closed, UiWindowChrome.MarkOf(s));
                if (closed) keep = false;
            }
            else visible = o.CloseButton && !o.FullScreen ? ui.BeginWindow($"{s.Title}{s.Id}", ref keep, flags) : ui.BeginWindowNoClose($"{s.Title}{s.Id}", flags);
            if (!o.FullScreen)
            {
                var (rx, ry, rw, rh) = ui.WindowRect;
                s.Placer.Drawn(UiViewport.Of(ui), rx, ry, rw, rh, visible);
            }
            var inner = ui.LookDepth;
            ui.ClassicHere = classic;  // its own ui.Look calls: the classic look too
            if (visible && !UiModCalls.Invoke(s.Owner, s.Draw, ui, $"screen '{s.Title}'") && Fault(s, s.Owner, $"screen '{s.Title}'")) keep = false;
            ui.ClassicHere = false;
            ui.RestoreLooks(inner);
            if (chrome) UiWindowChrome.End();
            else ui.EndWindow();
            ui.CurrentScreen = null;
            ui.RestoreLooks(looks);
            if (!keep) s.Close();
        }
    }

    /// <summary>The lines shown on <paramref name="screen"/> (null: not known): a <see cref="HudLine.PlayHudOnly"/> line only
    /// where no game menu covers the world.</summary>
    internal static HudLine[] HudShown(HudLine[] hud, GameScreen? screen)
    {
        if (screen is not { CoversWorld: true }) return hud;
        var any = false;
        foreach (var h in hud) any |= h.PlayHudOnly;
        return any ? hud.Where(h => !h.PlayHudOnly).ToArray() : hud;
    }

    /// <summary>Tests: this frame's HUD lines, drawn as the frame draws them.</summary>
    internal static void DrawHudForTests(UiDraw ui)
    {
        HudLine[] hud;
        lock (Lock) hud = _hud;
        DrawHud(ui, hud);
    }

    internal static void DrawHud(UiDraw ui, HudLine[] hud, GameScreen? currentScreen = null)
    {
        // Synchronize against the live collection under the same lock as removal. An old frame's array
        // must never restore the registration of a box whose last line has gone away.
        lock (Lock) HudPanels.SyncLines(_hud);
        if (hud.Length == 0) return;
        var playHudOnly = false;
        foreach (var h in hud) playHudOnly |= h.PlayHudOnly;
        var screen = currentScreen;
        if (playHudOnly && screen == null && Ui.Screens.TryRead(out var current)) screen = current;
        var arranging = HudPanels.Arranging;
        if (!arranging && playHudOnly) hud = HudShown(hud, screen);
        // Standalone Equipment covers play while the native screen still says InGame.
        // Suspend only lines that opted into play-only visibility, including their providers.
        var equipment = playHudOnly && !arranging && EquipmentManager.Capturing;
        var gameLook = UiHudLook.Active;  // the game look's boxes (UiHudLook.cs)
        // Outside arrangement, line boxes avoid registered panels and earlier drawn line boxes in deterministic anchor order.
        var groups = hud.GroupBy(h => h.Anchor).OrderBy(g => g.Key).ToArray();
        List<UiRect>? obstacles = null;
        if (!arranging)
        {
            var panels = HudPanels.Boxes(includeLines: false);
            if (panels.Count > 0) obstacles = new List<UiRect>(panels);
        }
        foreach (var group in groups)
        {
            var lines = new List<(string Text, Color Color, float W, float H)>();
            var rows = gameLook ? new List<HudRow>() : null;
            foreach (var h in group)
            {
                if (h.Disposed || h.Owner is { Alive: false } or { Unloading: true } ||
                    h.PlayHudOnly && (equipment || screen is { CoversWorld: true })) continue;
                var text = h.Text;
#pragma warning disable KILNX033 // the redesign's line parts
                var value = h.Value;
                var icon = h.Icon is { Handle: not 0 } im ? im : null;  // a disposed image is no icon
#pragma warning restore KILNX033
                if (h.Provider is { } p)
                {
                    // as the line's mod, like a window's draw: what it reads is read as that mod (05b review)
                    var got = new string?[1];
                    if (UiModCalls.Invoke(h.Owner, static a => a.Got[0] = a.P(), (P: p, Got: got), $"HUD line '{h.Id}'")) text = got[0] ?? "";
                    else
                    {
                        text = "!error";
                        if (Fault(h, h.Owner, $"HUD line '{h.Id}'")) h.Provider = null;
                    }
                    // A provider can move or dispose its own line while preparing the text.
                    if (h.Disposed || h.Anchor != group.Key || h.Owner is { Alive: false } or { Unloading: true }) continue;
                }
                if (rows != null)
                {
                    if (text.Length > 0 || !string.IsNullOrEmpty(value)) rows.Add(new HudRow(text, h.Color, icon, value));
                    continue;
                }
                // in another look the value follows the text (the icon is the game look's)
                if (!string.IsNullOrEmpty(value)) text = text.Length == 0 ? value : text + " \u00b7 " + value;
                if (text.Length == 0) continue;
                var (tw, th) = ui.MeasureText(text);
                lines.Add((text, h.Color, tw, th));
            }
            var layout = HudPanels.LineLayout(group.Key);
            // An editor still needs a handle for a covered or currently empty group. Measure one label
            // with the active look and suppress all drawing. Never call a covered line's provider.
            var measuredOnly = (rows?.Count ?? lines.Count) == 0;
            var original = measuredOnly && layout == null;
            if (measuredOnly)
            {
                if (!arranging || !UiViewport.Of(ui).Valid) continue;
                var label = group.Key.ToString();
                if (rows != null) rows.Add(new HudRow(label, Color.White));
                else
                {
                    var (w, h) = ui.MeasureText(label);
                    lines.Add((label, Color.White, w, h));
                }
                layout = (layout ?? new HudPanelLayout(group.Key, 0, 0)) with { Hidden = true };
            }
            var avoid = !arranging && !measuredOnly && obstacles is { Count: > 0 } ? obstacles : null;
            var drawn = rows != null ? UiHudLook.Draw(group.Key, rows, layout, avoid)
                : UiHudLook.DrawFallback(ui, group.Key, lines, layout, avoid);
            if (drawn is { } box)
            {
                HudPanels.LineDrawn(group.Key, original ? new(box.Original, box.Original, box.BaseScale, box.BaseScale) : box, measuredOnly);
                if (!arranging && !measuredOnly && layout is not { Hidden: true } && box.Rect.Width > 0 && box.Rect.Height > 0 &&
                    (obstacles != null || groups.Length > 1))
                    (obstacles ??= new List<UiRect>()).Add(box.Rect);
            }
        }
    }

    private static void DrawToasts(UiDraw ui, bool hideEveryday = false)
    {
        List<ToastItem> list;
        var now = DateTime.UtcNow;
        bool changed;
        if (UiToastsLook.Active)
        {
            // the game look: kiln.ui.chrome times, staggers and stacks them, and says when each is gone (UiToastsLook.cs)
            lock (Toasts) list = Toasts.ToList();
            if (list.Count == 0) return;
            if (hideEveryday) list = list.Where(static t => t.Dismiss).ToList();
            if (list.Count == 0) return;
            var gone = UiToastsLook.Draw(list, now, HudPanels.Boxes(includeLines: false));
            if (gone.Count == 0) return;
            lock (Toasts) Toasts.RemoveAll(gone.Contains);
            Recount();
            return;
        }
        lock (Toasts)
        {
            var before = Toasts.Count;
            Toasts.RemoveAll(t => t.Until <= now);
            changed = Toasts.Count != before;
            list = Toasts.ToList();
        }
        if (changed) Recount();
        if (hideEveryday) list = list.Where(static t => t.Dismiss).ToList();
        if (list.Count == 0) return;
        var s = ui.Scale;
        var stack = new UiToastsLook.FallbackStack(HudPanels.Boxes(includeLines: true), ui.Width, ui.Height, s);
        // each place its own stack, the newest nearest its edge (newest first): a bottom stack grows up, a top one down
        foreach (var t in Enumerable.Reverse(list))
        {
            var (w, h) = ui.MeasureText(t.Text);
            var left = (t.Until - now).TotalSeconds;
            var alpha = (byte)Math.Clamp(255 * Math.Min(1, left / 0.5) * Math.Min(1, (now - t.Start).TotalSeconds / 0.2), 0, 255);
            // in the player's look: its window colour, a status colour by kind, its text colour
            var p = KilnLook.Player;
            var accent = t.Kind switch { ToastKind.Success => p.Ok, ToastKind.Warning => p.Attention, ToastKind.Error => p.Warning, _ => p.Accent };
            var width = w + 28 * s;
            var (x0, y0) = stack.Place(t.At, width, h + 12 * s);
            var x1 = x0 + width;
            var y1 = y0 + h + 12 * s;
            // one the player clicks away: a click on it (only seen: the game gets it too)
            if (t.Dismiss && _leftPressed && ui.Pointer is { } ptr && ptr.X >= x0 && ptr.X < x1 && ptr.Y >= y0 && ptr.Y < y1) t.DismissAt(now);
            ui.DrawRect(x0, y0, x1, y1, GameColors.Night.WithAlpha((byte)(alpha * 0.88)), 5 * s);
            ui.DrawRect(x0, y0, x0 + 5 * s, y1, accent.WithAlpha(alpha), 2 * s);
            ui.DrawText(x0 + 16 * s, y0 + 6 * s, t.Text, p.Text.WithAlpha(alpha));
        }
    }

    // ---- window thread ----

    public static bool Key(in UiNative.Key k, int controller = -1, bool disconnected = false)
    {
        if (k.Vk == 0) return false;
        var pad = PadKeys.IsPad(k.Vk);  // a game controller's button (0.2.0-dev.30.5): its modifiers are the pad's
        var mods = (KeyMods)(k.Mods & (pad ? (uint)PadKeys.Mods : 7u));
        var down = k.Down != 0;
        // The classic tab uses the same press and release rules as the two-column Keys page.
        // A menu close or a text field taking focus cancels even on a pending release.
        if (_remapping is { } id)
        {
            if (!Ui.MenuOpen || k.TextInput != 0) SetRemapping(null);
            else
            {
                if (k.Repeat != 0) return true;
                var binding = KeyBindings.Find(id);
                if (down && binding is { WindowOnly: true } && !KeyBindings.WindowKeySupports(new KeyChord(k.Vk, mods))) return true;
                if (ClassicCapture.Id != id)
                    ClassicCapture.Arm(id, KeyDevice.Keyboard, modifierOnly: binding is { ClickModifier: true });
                var step = ClassicCapture.Take(k.Vk, k.Scan, mods, out var chord, down, controller, disconnected, classic: true);
                if (step is CaptureStep.Bind or CaptureStep.Cancel)
                {
                    TabStepForTests?.Invoke();
                    // this rebind ends (its capture has: nothing to cancel), unless the render thread armed another key or
                    // ended this one meanwhile: that stays as the player left it, and the press asks nothing (a rebind armed
                    // after this exchange is AskInTab's fence)
                    var ours = ReferenceEquals(Interlocked.CompareExchange(ref _remapping, null, id), id);
                    _boxEnded = Tuple.Create(RemapBox + id, Environment.TickCount64);
                    if (step == CaptureStep.Bind && ours) AskInTab(id, chord);
                    return true;
                }
                if (down) return step != CaptureStep.Pass;
            }
        }
        // a capture box (a ShroudForge mod's shortcut): the same rules as the Keys page's "press a key"
        if (_box is not null && (!Ui.MenuOpen || k.TextInput != 0)) _box = null;
        if (_box is { } box && (down || box.Edges))
        {
            if (k.Repeat != 0) return true;
            if (!box.Edges && !pad && KeyNames.ModOf(k.Vk) != KeyMods.None) return true;
            var result = box.Take(k.Vk, k.Scan, mods, down, controller, disconnected);
            if (result == CaptureResult.Done)
            {
                if (ReferenceEquals(_box, box)) _box = null;
                _boxEnded = Tuple.Create(box.Id, Environment.TickCount64);
            }
            // A release also ends any hold that began before capture.
            if (down) return result != CaptureResult.Pass;
        }
        // A text field blocks presses, but a hold that started before it still needs its release.
        if (k.TextInput != 0 && down) return false;
        if (KilnShell.Key(k.Vk, mods, down, k.Repeat != 0, pad)) return true;  // the Kiln shell: Q / E, letters for its pages
        var backKey = down && k.Repeat == 0 && (k.Vk == 0x1B || (k.Vk == 0x05 && mods == KeyMods.None));
        if (backKey && ConfirmPanel.KeyBack()) return true;  // a confirmation over a screen first
        if (backKey && UiLetterBoard.KeyBack()) return true;  // an open letter board before its screen
        if (backKey || (down && k.Repeat == 0 && k.Vk is PadKeys.B or PadKeys.Back))
        {
            if (EquipmentOverlayVisit.Active)
            {
                EquipmentOverlayVisit.Back(pad ? "controller back" : "keyboard or mouse back");
                return true;
            }
            var owned = EquipmentManager.Capturing;
            if (owned && EquipmentManager.BlockBack()) return true;
            EquipmentManager.CancelPending();
            if (owned) return true;
        }
        // Escape or plain Mouse4 closes the top Kiln screen (the game does not see it: Kiln has the keyboard while a screen is open)
        if (backKey && !Ui.MenuOpen)
        {
            var top = OpenScreens().LastOrDefault(s => s.Options.CloseOnEscape);
            if (top is not null)
            {
                top.Close();
                return true;
            }
        }
        // A Lua mod's close_key while its game-look screen is the top open screen and no modal covers it
        if (down && k.Repeat == 0 && !Ui.MenuOpen && !ConfirmPanel.ActiveOnScreens && !UiLetterBoard.IsLive &&
            EmfWindows.TryCloseKey(k.Vk, mods, OpenScreens().LastOrDefault()))
            return true;
        if (down && EquipmentManager.Capturing) return false;
        // A published table does not prove the game's UI frame hook started. Never take a pad action that has no
        // main-thread delivery path (including a binding with only an OnRelease handler).
        if (pad && !UiKeyDispatch.EnsureStarted()) return false;
        var consumed = false;
        var wheel = MouseKeys.IsWheel(k.Vk);
        // a controller's press on the game's selected slot (SlotClickOptions.Pad, 0.2.0-dev.30.5): during play and on the
        // game's screens, never while a Kiln screen has the input
        if (pad && down && k.Repeat == 0 && k.Captured == 0) consumed |= UiInventoryBridge.PadPress(new KeyChord(k.Vk, mods));
        // a Kiln screen has the mouse (the Keys page had its chance above): the wheel scrolls it, and no mouse press fires
        // a binding there; a button's release still ends a hold that began in play
        // a pad's button there navigates the screen (0.2.0-dev.30.5): no pad binding fires while a Kiln screen has the input
        if ((wheel || MouseKeys.IsButton(k.Vk) || pad) && k.Captured != 0 && down)
            return MouseKeys.IsButton(k.Vk) && HudMouseKey.ToggleOffFromMouse(k.Vk, mods);
        var physical = pad ? k.Vk | ((uint)Math.Max(controller, 0) << 16) : KeyNames.Sided(k.Vk, k.Scan);
        Dictionary<KeyContext, string?>? contexts = null;
        foreach (var b in KeyBindings.All)
        {
            if (b.Disposed) continue;
            if (!down)
            {
                if (!b.LetGo(physical)) continue;
                if (b.OnRelease is { } r)
                {
                    if (pad) UiKeyDispatch.Post(() => { if (!b.Disposed) UiModCalls.Invoke(b.Owner, static a => a(), r, $"key {b.Id} release"); }, release: true);
                    else UiModCalls.Invoke(b.Owner, static a => a(), r, $"key {b.Id} release");
                }
                continue;
            }
            if (!b.Enabled || !b.Matches(k.Vk, k.Scan, mods, pad)) continue;
            if (b == HudMouseKey.Binding && (k.Captured != 0 || wheel || !HudMouseKey.CanPress())) continue;
            if (EquipmentOverlayInput.TryPress(b, k.Vk, k.Scan, mods, pad, k.Captured != 0 || consumed,
                k.Repeat != 0, physical) is bool handled)
            {
                consumed |= handled;
                continue;
            }
            if (!EquipmentLauncher.AllowPress(b, k.Vk, k.Scan, mods, k.Captured != 0 || consumed)) continue;
            if (b.WindowOnly && !WindowKeyFires(b.Owner, k.Captured != 0)) continue;  // a mod's window key: in its window only
            // bindings keep working while a mod's own window has the input (its toggle key must close it); only the
            // Kiln menu takes the keys for itself
            if (k.Captured != 0 && !b.WhileCapturing && Ui.MenuOpen) continue;
            if (k.Captured == 0 && !b.OnGameScreens && ForPlay(k.Vk, mods) && !KeysAreForPlay()) continue;
            if (b.Scope is { } scope)
            {
                // One selector value per press, even if the first callback changes it.
                contexts ??= [];
                if (!contexts.TryGetValue(scope.Context, out var active))
                    contexts[scope.Context] = active = scope.Context.AtPress();
                if (active != scope.Value)
                {
                    if (b.ClickModifier && k.Repeat == 0) b.Hold(physical, active: false);
                    continue;
                }
            }
            if (k.Repeat != 0)
            {
                consumed |= b.Consume;
                continue;
            }
            if (!wheel) b.Hold(physical, active: true);  // a notch has no release
            Interlocked.Increment(ref b._presses);
            if (b.OnPress is { } p)
            {
                if (pad)
                {
                    Action press = b == HudMouseKey.Binding ? HudMouseKey.PadPress :
                        EquipmentLauncher.IsBinding(b) ? EquipmentManager.GuardPad(p) : p;
                    if (!UiKeyDispatch.Post(() => { if (!b.Disposed) UiModCalls.Invoke(b.Owner, static a => a(), press, $"key {b.Id}"); }))
                    {
                        b.LetGo(physical);
                        Interlocked.Decrement(ref b._presses);
                        continue; // a full queue must not take a press it cannot deliver
                    }
                }
                else UiModCalls.Invoke(b.Owner, static a => a(), p, $"key {b.Id}");
            }
            consumed |= b.Consume;
        }
        return consumed;
    }

    /// <summary>The Keys page's "press a key" ends on <paramref name="chord"/>: saved, or (the menu's key on the wheel or a pad's
    /// button) refused with the reason.</summary>
    private static void RemapTo(string id, KeyChord chord)
    {
        if (KeyBindings.Rebind(id, chord) || (id != KeyBindings.MenuId && id != ChatLogKey.Id))
            Hud.Toast($"{id}: {KeyLayout.Show(chord)}", ToastKind.Success, 2.5);
        else if (id == ChatLogKey.Id)
            Hud.Toast(KilnText.T("keys.toast.chat_log_mouse", ("key", chord)), ToastKind.Warning, 4);
        else if (chord.IsPad)
            Hud.Toast(KilnText.T("keys.toast.pad_menu", ("key", chord)), ToastKind.Warning, 4);
        else
            Hud.Toast(KilnText.T("keys.toast.wheel_menu", ("key", chord)), ToastKind.Warning, 4);
    }

    /// <summary>The binding fires only during play or while a Kiln screen is open (unless <see cref="KeyBinding.OnGameScreens"/>):
    /// a key that types, the wheel without Ctrl or Alt (the game's own screens scroll with it), or a game controller button.</summary>
    internal static bool ForPlay(uint vk, KeyMods mods) =>
        TypesText(vk, mods) || (MouseKeys.IsWheel(vk) && (mods & (KeyMods.Ctrl | KeyMods.Alt)) == 0) || PadKeys.IsPad(vk);

    /// <summary>The key would type a character in a text field (Shift still types).</summary>
    internal static bool TypesText(uint vk, KeyMods mods)
    {
        if ((mods & (KeyMods.Ctrl | KeyMods.Alt)) != 0) return false;
        return vk is 0x20 or >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or >= 0x60 and <= 0x6F or >= 0xBA and <= 0xC2 or >= 0xDB and <= 0xDF or 0xE2;
    }

    /// <summary>The player is playing, not in one of the game's own screens. The game's text fields (chat, a rename, the main
    /// menu's boxes) don't tell Kiln they have the keyboard: typing "skillpoints" in chat used to open a tree bound to K, and
    /// the rest of the line went to the Kiln screen (seen as capture on/off on every k at Play/43).
    /// Without the game UI hooks (an unknown build) this can't be known, so it says yes.</summary>
    private static bool KeysAreForPlay()
    {
        if (!UiNative.HasGameUi) return true;
        var kind = Ui.Screens.Current.Kind;
        return kind is ScreenKind.InGame or ScreenKind.None;
    }

    // ---- the Kiln menu (render thread) ----


    private static void Menu(UiDraw ui)
    {
        var s = ui.Scale;
        ui.NextWindowSize(760 * s, 520 * s, 4);
        ui.NextWindowPos(ui.Width / 2, ui.Height / 2, 8 /* Appearing: centred whenever it opens */, 0.5f, 0.5f);
        var open = true;
        if (ui.BeginWindow($"Kiln {Game.KilnVersion}###kiln.menu.main", ref open, ImGuiFlags.NoCollapse))
        {
            if (ui.BeginTabBar("kiln.menu.tabs"))
            {
                if (ui.BeginTab(KilnText.T("classic.tab.mods") + "###kiln.tab.mods")) { ModsTab(ui); ui.EndTab(); }
                if (ui.BeginTab(KilnText.T("classic.tab.network") + "###kiln.tab.network")) { NetworkTab(ui); ui.EndTab(); }
                if (ui.BeginTab(KilnText.T("classic.tab.keys") + "###kiln.tab.keys")) { KeysTab(ui); ui.EndTab(); }
                if (ui.BeginTab(KilnText.T("classic.tab.overlay") + "###kiln.tab.overlay")) { OverlayTab(ui); ui.EndTab(); }
                ui.EndTabBar();
            }
        }
        ui.EndWindow();
        if (!open) Ui.MenuOpen = false;
    }

    private static string? _configOpen;

    private static void ModsTab(UiDraw ui)
    {
        if (ShroudlinkMenu.Available || ShroudlinkMenu.Open)  // an open page keeps its way back when the bridge goes
        {
            if (ui.SmallButton(ShroudlinkMenu.Open ? KilnText.T("classic.mods.back") : KilnText.T("classic.mods.shroudlink"))) ShroudlinkMenu.Open = !ShroudlinkMenu.Open;
            if (ShroudlinkMenu.Open) { ShroudlinkMenu.Draw(ui); return; }
        }
        IReadOnlyList<ModEntry> mods;
        try { mods = Mods.All; }
        catch (Exception) { mods = []; }
        ui.Text(KilnText.T("classic.mods.count", ("loaded", mods.Count(m => m.IsLoaded)), ("found", mods.Count), ("side", Mods.Side)));
        if (ConfigScreens.HasConfigs("kiln"))
        {
            ui.SameLine();
            if (ui.SmallButton(_configOpen == "kiln" ? KilnText.T("classic.mods.kiln_settings_close") : KilnText.T("classic.mods.kiln_settings"))) _configOpen = _configOpen == "kiln" ? null : "kiln";
        }
        (string ModId, Action<UiDraw> Draw, ModContext? Owner, Handle H)[] pages;
        lock (Lock) pages = _configPages;
        if (ui.BeginTable("kiln.mods", KilnText.T("classic.mods.col_mod"), KilnText.T("classic.mods.col_version"), KilnText.T("classic.mods.col_side"), KilnText.T("classic.mods.col_state"), ""))
        {
            foreach (var m in mods)
            {
                ui.NextRow();
                ui.NextColumn();
                ui.Text(m.Name == m.Id ? m.Id : $"{m.Name} ({m.Id})");
                ui.Tooltip(m.Error ?? m.Directory);
                ui.NextColumn();
                ui.Text(m.Version);
                ui.NextColumn();
                ui.Text(m.Side.ToString().ToLowerInvariant());
                ui.NextColumn();
                var c = m.State switch { ModState.Loaded => Color.Green, ModState.Failed => Color.Red, ModState.Disabled => Color.Yellow, _ => Color.Gray };
                ui.Text(c, KilnText.T("classic.mods.state." + m.State.ToString().ToLowerInvariant()));
                if (m.Error is { } err) ui.Tooltip(err);
                ui.NextColumn();
                if (pages.Any(p => p.ModId == m.Id) || ConfigScreens.HasConfigs(m.Id))  // generated pages: ConfigScreens.cs
                {
                    using (ui.Id(m.Id))
                        if (ui.SmallButton(_configOpen == m.Id ? KilnText.T("classic.mods.config_close") : KilnText.T("classic.mods.config"))) _configOpen = _configOpen == m.Id ? null : m.Id;
                }
            }
            ui.EndTable();
        }
        StatusSection(ui);
        if (_configOpen is { } open)
        {
            ui.Separator(KilnText.T("classic.mods.config_of", ("mod", open)));
            ConfigScreens.Draw(ui, open);
            foreach (var p in pages.Where(p => p.ModId == open))  // an older mod's page in the look it had (UiWindowChrome.InvokeModPage)
                if (!UiWindowChrome.InvokeModPage(ui, p.Owner, p.Draw, $"config page {open}") && Fault(p.Draw, p.Owner, $"config page {open}")) p.H.Dispose();
        }
        else if (pages.Length == 0)
        {
            ui.TextDisabled(KilnText.T("classic.mods.no_pages"));
        }
    }

    /// <summary>Whether <paramref name="modId"/> has anything in the Kiln menu's Settings: generated fields of a typed config, a page
    /// of its own (Ui.AddConfigPage) or an action row (Ui.AddSettingsActions). The Settings directory lists such a mod and the Mods
    /// page offers its Settings button; the route "owner:&lt;modId&gt;" opens its form. One definition: SettingsOwners.Has.</summary>
    internal static bool HasSettingsFor(string modId) => SettingsOwners.Has(modId);

    /// <summary>The mods that added a page of their own with Ui.AddConfigPage (the Settings directory lists them).</summary>
    internal static IReadOnlyList<string> ConfigPageMods()
    {
        lock (Lock) return _configPages.Select(p => p.ModId).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>The pages <paramref name="modId"/> added with Ui.AddConfigPage, drawn as its mod's code (Settings, the mod's form).</summary>
    internal static void DrawConfigPages(UiDraw ui, string modId)
    {
        (string ModId, Action<UiDraw> Draw, ModContext? Owner, Handle H)[] pages;
        lock (Lock) pages = _configPages;
        foreach (var p in pages)
        {
            if (p.ModId != modId) continue;
            var looks = ui.LookDepth;
            // an older mod's page in the look, scale and text size it had in 0.2.0-dev.32.1, as in the mod manager's details
            // (UiWindowChrome.InvokeModPage): inside the Settings form's token look, too
            if (!UiWindowChrome.InvokeModPage(ui, p.Owner, p.Draw, $"config page {modId}") && Fault(p.Draw, p.Owner, $"config page {modId}"))
                p.H.Dispose();
            ui.RestoreLooks(looks);
        }
    }

    /// <summary>A mod's config inline in the mod manager's details: the generated pages (ConfigScreens) and the pages it
    /// registered with Ui.AddConfigPage, under a "SETTINGS" label.</summary>
    internal static void DrawConfig(UiDraw ui, string modId, float s, Action<UiDraw, string, float> label)
    {
        (string ModId, Action<UiDraw> Draw, ModContext? Owner, Handle H)[] pages;
        lock (Lock) pages = _configPages;
        var generated = ConfigScreens.HasConfigs(modId);
        var any = generated;
        foreach (var p in pages)
            if (p.ModId == modId) { any = true; break; }
        if (!any) return;
        label(ui, KilnText.T("configpage.caption"), s);
        if (generated) ConfigScreens.Draw(ui, modId);
        foreach (var p in pages)
        {
            if (p.ModId != modId) continue;
            var looks = ui.LookDepth;
            // an older mod's page in the look, scale and text size it had in 0.2.0-dev.32.1 (UiWindowChrome.InvokeModPage)
            if (!UiWindowChrome.InvokeModPage(ui, p.Owner, p.Draw, $"config page {modId}") && Fault(p.Draw, p.Owner, $"config page {modId}"))
                p.H.Dispose();
            ui.RestoreLooks(looks);
        }
    }

    /// <summary>What mods say about themselves (<see cref="StatusLines"/>): the last snapshot; the sources run on a worker about
    /// twice a second, never on the render thread.</summary>
    private static void StatusSection(UiDraw ui)
    {
        IReadOnlyList<ModStatus> status;
        try { status = StatusLines.Snapshot(TimeSpan.FromMilliseconds(500)); }
        catch (Exception) { return; }
        if (status.Count == 0 || !ui.CollapsingHeader(KilnText.T("classic.mods.status", ("count", status.Count)), true)) return;
        foreach (var m in status)
        {
            ui.TextDisabled(m.Name == m.ModId ? m.ModId : $"{m.Name} ({m.ModId})");
            foreach (var line in m.Lines) ui.TextWrapped("  " + line);
        }
    }

    internal static void NetworkTab(UiDraw ui)
    {
        var st = Network.Status;
        ui.Text(st.Available ? KilnText.T("network.on") : KilnText.T("network.off"));
        var roles = st.ServerRole && st.ClientRole ? KilnText.T("network.role.both") : st.ServerRole ? KilnText.T("network.role.server")
                  : st.ClientRole ? KilnText.T("network.role.client") : KilnText.T("network.role.none");
        ui.TextDisabled(KilnText.T("network.stats", ("role", roles), ("in", st.FramesIn), ("out", st.FramesOut), ("dropped", st.Dropped),
            ("channels", st.Channels), ("largest", st.MaxFrame)));
        if (Network.Server is { } srv)
        {
            ui.Separator(KilnText.T("network.server.caption"));
            var c = srv.State switch { NetPeerState.Ready => Color.Green, NetPeerState.Rejected => Color.Red, NetPeerState.Vanilla => Color.Yellow, _ => Color.Gray };
            ui.Text(c, srv.State switch
            {
                NetPeerState.Ready => KilnText.T("network.server.ready", ("version", srv.KilnVersion)),
                NetPeerState.Vanilla => KilnText.T("network.server.vanilla"),
                NetPeerState.Rejected => KilnText.T("network.server.rejected"),
                _ => KilnText.T("network.server.handshake"),
            });
            if (srv.RoundTrip is { } rtt) ui.Text(KilnText.T("network.server.round_trip", ("ms", rtt.TotalMilliseconds)));
            foreach (var w in srv.Warnings) ui.Text(Color.Yellow, w);
            if (srv.Mods.Count > 0) ui.TextWrapped(KilnText.T("network.server.mods", ("mods", string.Join(", ", srv.Mods.Select(m => $"{m.Id} {m.Version}")))));
            SyncLines(ui);
        }
        else
        {
            ui.TextDisabled(KilnText.T("network.server.none"));
        }
        var peers = Network.Peers;
        if (peers.Count > 0 && ui.CollapsingHeader(KilnText.T("network.clients.caption", ("count", peers.Count)) + "###kiln.net.clients", true))
        {
            if (ui.BeginTable("kiln.peers", KilnText.T("network.clients.col_player"), KilnText.T("network.clients.col_state"), "Kiln",
                    KilnText.T("network.clients.col_mods"), KilnText.T("network.clients.col_rtt"), KilnText.T("network.clients.col_frames")))
            {
                foreach (var p in peers)
                    ui.Row(p.Name, KilnText.T("network.peer." + p.State.ToString().ToLowerInvariant()), p.KilnVersion ?? "-", p.Mods.Count.ToString(),
                        p.RoundTrip is { } r ? KilnText.T("network.ms", ("ms", r.TotalMilliseconds)) : "-", $"{p.FramesIn}/{p.FramesOut}");
                ui.EndTable();
            }
        }
        if (st.ServerRole && ui.CollapsingHeader(KilnText.T("network.admission") + "###kiln.net.admission"))
            foreach (var line in NetAdmission.StatusLines()) ui.Text(line);
        if (Network.Channels.Count > 0 && ui.CollapsingHeader(KilnText.T("network.channels.caption", ("count", Network.Channels.Count)) + "###kiln.net.channels"))
            foreach (var ch in Network.Channels)
                ui.Text(ch.Required
                    ? KilnText.T("network.channels.required", ("name", ch.Name), ("version", ch.Version), ("in", ch.MessagesIn), ("out", ch.MessagesOut))
                    : KilnText.T("network.channels.line", ("name", ch.Name), ("version", ch.Version), ("in", ch.MessagesIn), ("out", ch.MessagesOut)));
        ReplicationSection(ui);
    }

    /// <summary>The network inspector (Kiln.Replication): what this process's game sends each peer, per channel. Off
    /// until switched on here (counting costs a little on the network jobs); a dedicated server shows the same with
    /// the repl commands.</summary>
    private static void ReplicationSection(UiDraw ui)
    {
        try
        {
            ReplicationLines(ui);
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or MissingMethodException)
        {
            // Kiln.Replication absent: no section
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ReplicationLines(UiDraw ui)
    {
        if (!ReplicationView.Available || !ui.CollapsingHeader(KilnText.T("network.repl.caption") + "###kiln.net.repl")) return;
        var on = ReplicationView.CountingOn;
        if (ui.Checkbox(KilnText.T("network.repl.count") + "###kiln.net.repl.on", ref on)) ReplicationView.SetCounting(on);
        if (!on)
        {
            ui.TextWrapped(KilnText.T("network.repl.off"));
            return;
        }
        foreach (var line in ReplicationView.Lines) ui.TextWrapped(line);
    }

    /// <summary>Kiln's server-to-client sync, client side (docs/kiln/sync.md).</summary>
    private static void SyncLines(UiDraw ui)
    {
        try
        {
            var cs = ContentSync.Status;
            var c = cs.State switch { ContentSyncState.Applied => Color.Green, ContentSyncState.Failed => Color.Red, _ => Color.Gray };
            ui.Text(c, cs.State switch
            {
                ContentSyncState.Applied => KilnText.T("network.sync.applied", ("count", cs.Applied),
                    ("reset", cs.Reset > 0 ? KilnText.T("network.sync.reset", ("count", cs.Reset)) : ""),
                    ("errors", cs.Errors > 0 ? KilnText.T("network.sync.errors", ("count", cs.Errors)) : ""), ("kib", cs.Bytes / 1024.0)),
                ContentSyncState.Hosting => KilnText.T("network.sync.hosting"),
                ContentSyncState.Waiting => KilnText.T("network.sync.waiting", ("detail", cs.Detail)),
                ContentSyncState.Failed => KilnText.T("network.sync.failed", ("detail", cs.Detail)),
                _ => KilnText.T("network.sync.none"),
            });
            var n = ConfigSync.ServerConfigs;
            ui.Text(n > 0 ? Color.Green : Color.Gray, ConfigSync.LastReceived is { } r
                ? KilnText.T("network.sync.configs", ("count", r.Configs), ("used", n))
                : KilnText.T("network.sync.configs_none"));
        }
        catch (Exception)
        {
            // Kiln.Content absent: no content sync line
        }
    }

    internal static void KeysTab(UiDraw ui)
    {
        _keysDrawn = true;
        // Escape and the menu key close the menu inside kiln.ui, and no frame is built while it is closed: a gap since the tab
        // was last drawn means the menu was closed in between, and a rebind armed before that is gone
        var now = Environment.TickCount64;
        if (now - _keysDrawnAtMs > 250)
        {
            SetRemapping(null);
            _tabAsked = null;
        }
        _keysDrawnAtMs = now;
        // wrapped: a single line was cut off at the menu's width in the game (inbox 40)
        ui.TextWrapped(UiNative.MouseKeysAvailable ? KilnText.T("keys.help_mouse") : KilnText.T("keys.help"));
        if (UiNative.PadKeysAvailable) ui.TextWrapped(KilnText.T("keys.help_pad"));
        if (!ui.BeginTable("kiln.keys", KilnText.T("keys.col_action"), KilnText.T("keys.col_key"), KilnText.T("keys.col_default"), "")) return;
        KeyLine(ui, KeyBindings.MenuId, KilnText.T("keys.menu"), KeyBindings.MenuKey, KeyBindings.MenuDefault);
        foreach (var g in KeyBindings.All.GroupBy(b => b.Category))
            foreach (var b in g)
                KeyLine(ui, b.Id, $"{g.Key}: {b.Description}", b.Keys, b.Default);
        ui.EndTable();
    }

    /// <summary>One row of the Keys page: the action, its key (click to rebind), the default, Reset when it differs and
    /// Unbind (the key becomes None) for every binding but the menu's own key, which would lock the menu away. While a pressed
    /// key waits for the player's answer: the question under the action, with Cancel and Confirm.</summary>
    internal static void KeyLine(UiDraw ui, string id, string what, KeyChord key, KeyChord def) => KeyLine(ui, id, what, KeySlots.Of(key), def);

    /// <summary><see cref="KeyLine(UiDraw, string, string, KeyChord, KeyChord)"/> for a binding's two keys: both show ("F8 /
    /// Pad:A"), a press binds its own device's (the other stays), Unbind takes both.</summary>
    internal static void KeyLine(UiDraw ui, string id, string what, KeySlots keys, KeyChord def)
    {
        var key = keys.Key;
        var shown = keys.Keyboard.IsNone || keys.Pad.IsNone ? KeyLayout.Show(key) : KeyLayout.Show(keys.Keyboard) + " / " + KeyLayout.Show(keys.Pad);
        using var _ = ui.Id(id);
        ui.NextRow();
        ui.NextColumn();
        ui.Text(what);
        ui.Tooltip(id);
        if (id == HudMouseKey.Id && ui.SmallButton(HudMouseKey.ModeLabel + "###hudmouse")) HudMouseKey.SwitchMode();
        // a pressed key waits for the player's answer; another key from elsewhere meanwhile (a mod's code) ends the question
        var asked = _tabAsked is { } q && q.Id == id ? q : null;
        if (asked is not null && KeyOn(keys, asked.New.IsPad) != asked.Old)
        {
            Interlocked.CompareExchange(ref _tabAsked, null, asked);
            asked = null;
        }
        if (asked is not null)
        {
            ui.TextWrapped(asked.Old.IsNone
                ? KilnText.T("keyspage.info.bind", ("to", KeyLayout.Show(asked.New)))
                : KilnText.T("keyspage.info.change", ("from", KeyLayout.Show(asked.Old)), ("to", KeyLayout.Show(asked.New))));
            // here, not in the last column: once answered, Reset and Unbind stand there, and a double-click pressed them too
            var cancel = ui.SmallButton(KilnText.T("keyspage.keep_key"));
            ui.SameLine();
            var confirm = ui.SmallButton(KilnText.T("keyspage.confirm"));
            // the press that was captured is no answer, Cancel or Confirm (ImGui gets that Enter or Space too)
            if ((cancel || confirm) && !CaptureJustEnded(RemapBox + id)) AnswerInTab(confirm, asked);
        }
        ui.NextColumn();
        // the names in the player's keyboard layout (KeyLayout: "Ü" where Kiln stores LeftBracket); the stored form stays.
        // One id while the label changes, so ImGui's navigation may press it with the Enter or Space that just ended the
        // rebind: that press does not arm it again (as a ShroudForge shortcut's capture box)
        if (ui.Button((_remapping == id ? KilnText.T("keys.press") : shown) + "###key", 160 * ui.Scale) &&
            !CaptureJustEnded(RemapBox + id))
            SetRemapping(_remapping == id ? null : id);
        ui.NextColumn();
        ui.TextDisabled(KeyLayout.Show(def));
        ui.NextColumn();
        if (asked is not null) return;  // one question at a time
        var reset = keys.Items.Count != 0 ? keys.Items.Any(s => s.IsOverridden) : keys != KeySlots.Of(def);
        if (reset && ui.SmallButton(KilnText.T("keys.reset"))) KeyBindings.Reset(id);
        if (id == KeyBindings.MenuId || key.IsNone) return;
        if (reset) ui.SameLine();
        if (ui.SmallButton(KilnText.T("keys.unbind")))
        {
            if (_remapping == id) SetRemapping(null);
            KeyBindings.Rebind(id, KeyChord.None);
        }
    }

    internal static void OverlayTab(UiDraw ui)
    {
        var s = Ui.Status;
        ui.Text(KilnText.T("overlay.surface", ("width", s.Width), ("height", s.Height), ("format", s.Format), ("scale", s.Scale)));
        ui.Text(KilnText.T("overlay.frames", ("presents", s.Presents), ("drawn", s.FramesDrawn), ("ms", s.FrameMs)));
        if (s.Error.Length > 0) ui.Text(Color.Red, s.Error);
        int windows, hud;
        lock (Lock)
        {
            windows = _windows.Length;
            hud = _hud.Length;
        }
        ui.Text(KilnText.T("overlay.counts", ("windows", windows), ("hud", hud), ("handlers", FrameHandlers.Count)));
        var g = Ui.Screens.Current;
        ui.Text(g.Crafting is not { } c
            ? KilnText.T("overlay.screen", ("kind", g.Kind), ("state", g.State), ("hud", g.Hud), ("language", g.Language), ("frame", g.Frame))
            : c.AtStation
                ? KilnText.T("overlay.screen_station", ("kind", g.Kind), ("state", g.State), ("hud", g.Hud), ("language", g.Language),
                    ("frame", g.Frame), ("workshop", c.Workshop), ("recipe", c.Recipe))
                : KilnText.T("overlay.screen_own", ("kind", g.Kind), ("state", g.State), ("hud", g.Hud), ("language", g.Language),
                    ("frame", g.Frame), ("workshop", c.Workshop), ("recipe", c.Recipe)));
        ui.Text(Ui.Crafting.MenuAvailable
            ? KilnText.T("overlay.panels_on", ("screens", OpenScreens().Count), ("panels", Ui.Crafting.VisiblePanels))
            : KilnText.T("overlay.panels_off", ("screens", OpenScreens().Count), ("panels", Ui.Crafting.VisiblePanels)));
        if (ui.Button(KilnText.T("overlay.test_toast"))) Hud.Toast(KilnText.T("overlay.test_toast_text"), ToastKind.Success);
    }
}

/// <summary>Delegates owned by mods, for the render thread (snapshot iteration).</summary>
/// <param name="api">The member that adds to it, as a late call's log line names it (<c>Ui.Frame</c>).</param>
internal sealed class OwnedList<T>(string api) where T : Delegate
{
    private readonly object _lock = new();
    private (T Fn, ModContext? Owner)[] _items = [];

    public int Count => _items.Length;

    /// <summary>Adds <paramref name="fn"/> for the calling mod; a late call (code of a mod that unloaded) adds nothing.</summary>
    public void Add(T? fn)
    {
        if (fn is null) return;
        if (!UiModCalls.TryCaller(api, fn, out var owner)) return;
        UiModCalls.Watch(owner);
        lock (_lock)
        {
            UiModCalls.RequireAlive(owner);
            _items = [.. _items, (fn, owner)];
        }
    }

    public void Remove(T? fn)
    {
        if (fn is null) return;
        lock (_lock)
        {
            var i = Array.FindLastIndex(_items, x => x.Fn == fn);
            if (i >= 0) _items = _items.Where((_, k) => k != i).ToArray();
        }
    }

    public void RemoveOwnedBy(ModContext mod)
    {
        lock (_lock) _items = _items.Where(x => !ReferenceEquals(x.Owner, mod)).ToArray();
    }

    public (T Fn, ModContext? Owner)[] Snapshot() => _items;
}

/// <summary>Started by Kiln's service autostart (or the first use).</summary>
internal static class UiStartup
{
    static UiStartup()
    {
        UiCaps.Rows.Ensure();
        // A dedicated host can refresh the catalog without opening the overlay.
        MetadataRefresh.Read = PageMods.RefreshMetadata;
        // kiln:ui.entityscreens (0.2.0-dev.32.3): both sides, before any hello lists the channels (the server answers a
        // client's chest, factory and altar opens; a client links kiln-core's questions to it)
        UiEntityScreensNet.Start();
        // kiln:shields (0.2.0-dev.32.37): both sides, before any hello: shields (absorbs) from the server to its clients' bars
        ShieldBarsRuntime.Start();
        UiEngine.EnsureStarted();
        EquipmentPanel.Install();
        PlayerStorageAmmoUi.Install();  // the HUD half of PlayerStorage.Client.ProvideAmmo (0.2.0-dev.30.7)
        ModAttributePanel.Install();    // mods' own attributes beside the character screen (0.2.0-dev.32.37); drawn only with some
        ModAttributeItemLines.Install();  // items' mod attribute bonuses in their tooltips, as the world that runs has them (0.2.0-dev.32.37)
    }
}
