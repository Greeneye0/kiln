// SPDX-License-Identifier: MIT
// Kiln.Map's runtime: the view now (kiln.map), the presses (one owning KeyInput listener on the window thread: it reads
// the view and the markers, decides at once whether the game gets the press and whether Kiln's menu takes it
// (MapGameMenu.Decide: only MapGameMenu.Opening's handlers, guarded, run there), and queues the click), and the dispatch
// on the game's main thread (Clicked, then the menu). Testable: the view, the markers, the
// client area and the transport are replaceable (MapNative's overrides, ClientArea, MapRuntime.Transport).
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>The game window's client area and cursor (Win32), replaceable in tests. Plain [DllImport] externs as the other
/// services' (Kiln.Ui's KeyLayout): gen-apis' ApiScan compiles the sources without source generators, and a
/// [LibraryImport] partial has no body there.</summary>
internal static class ClientArea
{
    internal static Func<Vector2?>? SizeOverride;
    internal static Func<Vector2?>? CursorOverride;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hwnd, out Rect rect);

    [DllImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point p);

    [DllImport("user32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(nint hwnd, ref Point p);

    /// <summary>The client size of the window in front (the game's, while it gets input), or Kiln's overlay size.</summary>
    public static Vector2? Size()
    {
        if (SizeOverride is { } o) return o();
        try
        {
            if (OperatingSystem.IsWindows() && GetClientRect(GetForegroundWindow(), out var r) && r.Right > r.Left && r.Bottom > r.Top)
                return new Vector2(r.Right - r.Left, r.Bottom - r.Top);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        var s = Ui.Status;
        return s.Width > 0 && s.Height > 0 ? new Vector2(s.Width, s.Height) : null;
    }

    /// <summary>The cursor in the front window's client pixels, or null.</summary>
    public static Vector2? Cursor()
    {
        if (CursorOverride is { } o) return o();
        try
        {
            if (!OperatingSystem.IsWindows() || !GetCursorPos(out var p)) return null;
            var w = GetForegroundWindow();
            return w != 0 && ScreenToClient(w, ref p) ? new Vector2(p.X, p.Y) : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}

internal static class MapRuntime
{
    /// <summary>A view older than this counts as the map closed (the UI stopped drawing it).</summary>
    internal const ulong FreshMs = 250;

    /// <summary>A marker is under the cursor within this many UI units of its point (about half a map icon).</summary>
    internal const float HitRadiusUnits = 14f;

    internal static IMapTransport Transport = new NetworkMapTransport();

    private static readonly object Lock = new();
    private static bool _started, _clientStarted;
    private static KeyListener? _listener;
    private static readonly MapHandlers<MapClick> OnClicked = new("Map.Clicked");
    private static readonly MapHandlers<MapRelease> OnReleased = new("Map.Released");

    /// <summary>Tests: the Map.Clicked handlers held now.</summary>
    internal static int ClickedCount => OnClicked.Count;
    internal static int ReleasedCount => OnReleased.Count;

    /// <summary>A click (no <see cref="Release"/>) or the end of one, in the order they happened.</summary>
    private readonly record struct Happened(MapReleases.Pressed Press, MapRelease? Release);
    private static readonly ConcurrentQueue<Happened> Queue = new();
    private static readonly object PressGate = new();  // a press and its click, or an end and its release, go in as one
    private static int _dispatchPosted;

    // ---- the view ----

    internal static MapView? CurrentView()
    {
        EnsureClient();
        var d = MapNative.ReadView();
        if (d is null || !d.Open || !d.HasPixels || d.AgeMs > FreshMs) return null;
        // the screen it is of (kiln.map v2): the generation of the same UI frame, else unknown (0)
        if (MapNative.ReadState(out _) is { } st && st.Frame == d.Frame && st.Session == d.Session && st.Open)
            d = d with { Generation = st.Generation };
        var size = ClientArea.Size();
        return size is { } s && s.X > 0 && s.Y > 0 ? new MapView(d, s) : null;
    }

    // ---- start ----

    /// <summary>Opens kiln:map (both sides; at the first service tick, before anyone joins). Idempotent.</summary>
    internal static void EnsureStarted()
    {
        lock (Lock)
        {
            if (_started) return;
            _started = true;
            using var _ = AsKiln();  // Kiln's own channel, never the mod's whose call got here first
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            try { Transport.Open(MapActionServer.OnRequest, MapActionClient.OnAnswer); }
            catch (Exception e) { MapCalls.Log(LogLevel.Warn, $"kiln:map could not be opened: {e.Message}"); }
            try { NativeMapActionsRuntime.Start(); }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException)
            { MapCalls.Log(LogLevel.Warn, $"native map-action transport could not start: {e.Message}"); }
            MapOfferRuntime.Start();  // kiln:map.offers (0.2.0-dev.32.17): a server's offers, opened before anyone joins
        }
        if (MapCustomPinStore.HasSavedFilesOnDisk()) EnsureClient();
    }

    /// <summary>Runs Kiln.Map's own subscriptions as Kiln's (no mod), whatever mod's call got here: they must outlive it.</summary>
    internal static KilnScope AsKiln() => new(ModContext.CurrentMod);

    internal readonly struct KilnScope : IDisposable
    {
        private readonly ModContext? _previous;

        public KilnScope(ModContext? previous)
        {
            _previous = previous;
            ModContext.CurrentMod = null;
        }

        public void Dispose() => ModContext.CurrentMod = _previous;
    }

    /// <summary>On a game client, the first time a mod uses the map (a Clicked handler, a menu registration, a view read):
    /// kiln.map's hooks (its first view call installs them), the press listener and the client step. Nothing of it runs
    /// for players whose mods never touch the map. Idempotent.</summary>
    internal static void EnsureClient()
    {
        EnsureStarted();
        lock (Lock)
        {
            if (_clientStarted || !IsGameClient()) return;
            _clientStarted = true;
        }
        using var kiln = AsKiln();
        using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
        try
        {
            _ = MapNative.ReadView();  // installs kiln.map's hooks, so the first press already has a view
            Client.Tick += (in TickInfo _) => ClientStep();
            ServiceTick.Add("kiln.map releases", static (in TickInfo _) => MenuStep());
            Events.On<RenderFrameEvent>(frame =>
            {
                MapActionHold.Draw(frame);
                MapCustomPinUi.Draw(frame);
            });
            if (Ui.Available)
            {
                var l = KeyInput.Listen(OnKey, KeyListenFlags.Own | KeyListenFlags.Pointer | KeyListenFlags.Mouse);
                if (l.Ok) _listener = l;
                else MapCalls.Log(LogLevel.Warn, $"map clicks are off: {l.Reason}");
            }
        }
        catch (Exception e)
        {
            MapCalls.Log(LogLevel.Warn, $"map clicks could not start: {e.Message}");
        }
        MapCaps.Rows.Refresh();
    }

    internal static Func<bool>? IsClientOverride;
    private static bool IsGameClient() => IsClientOverride?.Invoke() ?? (Client.Available && Client.IsClient);

    internal static bool Listening => _listener is not null;
    internal static bool ClientStarted => _clientStarted;

    // ---- the presses (window thread) ----

    private static bool OnKey(KeyPress k)
    {
        if (MapActionHold.Input(k)) return true;
        if (!k.Down || k.Repeat || k.Owned || k.Captured || k.TextInput) return false;
        // Kiln's Map.Close runs (the game's close, then its fade): every mouse press is kept from the game with its
        // release, so nothing clicks the fading map and no press carries into the game's controls (GitHub issue 178)
        if (k.VirtualKey is 0x01 or 0x02 or 0x04 or 0x05 or 0x06 && MapControl.TakesPresses()) return true;
        MapButton button;
        switch (k.VirtualKey)
        {
            case 0x01: button = MapButton.Left; break;
            case 0x02: button = MapButton.Right; break;
            case 0x04: button = MapButton.Middle; break;
            case 0x05: button = MapButton.Back; break;
            case 0x06: button = MapButton.Forward; break;
            default: return false;
        }
        var at = k.Position ?? ClientArea.Cursor();
        return at is { } p && Press(button, k.Mods, p);
    }

    /// <summary>One press at <paramref name="pixel"/>: true = the game never sees it (its map menu was cancelled or moved
    /// to another trigger, MapGameMenu; Kiln's menu may take it). Queues the click when it is on the open map. The only mod
    /// code that runs here is MapGameMenu.Opening's (guarded), at the game's menu trigger.</summary>
    internal static bool Press(MapButton button, KeyMods mods, Vector2 pixel)
    {
        try
        {
            if (CurrentView() is not { } view || !view.TryScreenToWorld(pixel, out var world)) return false;
            var marker = HitTest(view, pixel);
            var click = new MapClick(button, mods, pixel, world, marker, view) { Height = marker?.Position.Y };
            // while Kiln's menu is open a press is no new click (the menu closes on it), but the game's menu keeps its trigger
            var popup = MapPopup.IsOpen;
            var (game, kiln) = MapGameMenu.Decide(click, !popup && (MapMenuModel.Applies(marker) || (marker is null && MapCustomPinStore.HasKinds) || MapCustomPinUi.HitTest(view, pixel) is not null));
            if (popup) return !game;
            click = click with { OpenedMenu = kiln, ReachedGame = game };
            lock (PressGate)
            {
                if (Queue.Count >= 16) return !game;
                var press = MapReleases.Start(click, out var earlier);
                // this button came up and went down again between two steps
                if (earlier is not null) QueueRelease(earlier, MapReleaseCause.LetGo);
                Queue.Enqueue(new(press, null));
            }
            if (Interlocked.Exchange(ref _dispatchPosted, 1) == 0) Transport.PostClient(Dispatch);
            return !game;
        }
        catch (Exception e)
        {
            MapCalls.Log(LogLevel.Error, $"a map press failed: {e.Message}");
            return false;
        }
    }

    /// <summary>The Kiln marker under <paramref name="pixel"/>: the nearest within <see cref="HitRadiusUnits"/>.</summary>
    internal static MapMarkerRef? HitTest(MapView view, Vector2 pixel)
    {
        var radius = HitRadiusUnits * view.PixelsPerUnit;
        MapMarkerRow? best = null;
        var bestD = float.MaxValue;
        foreach (var r in MapNative.ReadMarkers())
        {
            var at = view.WorldToScreen(r.Position);
            var d = Vector2.Distance(at, pixel);
            if (float.IsFinite(d) && d <= radius && d < bestD) (best, bestD) = (r, d);
        }
        return best is { } b ? new MapMarkerRef(b.Key, b.Owner, b.Source, new MarkerIcon(b.Icon), b.Position) : null;
    }

    // ---- the dispatch (main thread) ----

    internal static void Dispatch()
    {
        Volatile.Write(ref _dispatchPosted, 0);
        while (Queue.TryDequeue(out var next))
        {
            if (next.Release is { } release)
            {
                if (next.Press.Delivered) OnReleased.Raise(release);
                continue;
            }
            var click = next.Press.Click;
            next.Press.Delivered = true;
            OnClicked.Raise(click);
            if (click.OpenedMenu)
            {
                var items = MapMenuModel.Build(click);
                if (!items.Any(i => !i.IsHeading)) continue;
                MapPopup.Open(click, items);
                MapOfferClient.Opened(click, items);  // a server's offer with a provider: its submenu is asked for now
                continue;
            }
            if (click.Button == MapButton.Left && click.Mods == KeyMods.None && MapCustomPinUi.HitTest(click.View, click.Pixel) is { } pin)
                MapCustomPinUi.OpenEdit(pin);
        }
    }

    private static void QueueRelease(MapReleases.Pressed press, MapReleaseCause cause) =>
        Queue.Enqueue(new(press, new MapRelease(press.Click, cause, cause == MapReleaseCause.LetGo ? MapReleases.CursorOnMap() : null)));

    /// <summary>The buttons that came up since the last step. Main thread.</summary>
    internal static void StepReleases(bool worldEnded = false)
    {
        if (!MapReleases.Any) return;
        lock (PressGate)
        {
            var ended = MapReleases.TakeEnded(worldEnded);
            if (ended.Count == 0) return;
            foreach (var (press, cause) in ended) QueueRelease(press, cause);
        }
        Dispatch();
    }

    // Client.Tick stops with the client world, and a button can be down then (the server went away): the main menu's tick,
    // on the same thread, ends the press. A click no handler has seen by then goes with its world, and so does its release.
    private static void MenuStep()
    {
        if ((!MapReleases.Any && Queue.IsEmpty) || Lifecycle.IsServerRunning || Client.InGame) return;
        EndWorld();
    }

    internal static void EndWorld()
    {
        var waiting = Queue.Count;
        for (var i = 0; i < waiting && Queue.TryDequeue(out var next); i++)
            if (next.Release is not null) Queue.Enqueue(next);
        StepReleases(worldEnded: true);
        if (!Queue.IsEmpty) Dispatch();
    }

    private static void ClientStep()
    {
        StepReleases();
        MapActionHold.Step(MapNativeActions.Captured() || MapPopup.IsOpen);
        MapActionClient.Expire(Transport.NowMs);
        MapOfferClient.Expire(Transport.NowMs);
        MapPopup.Step();
        MapCustomPinStore.Step();
    }

    internal static void AddClicked(Action<MapClick>? fn)
    {
        if (OnClicked.Add(fn)) EnsureClient();
    }

    internal static void RemoveClicked(Action<MapClick>? fn) => OnClicked.Remove(fn);

    internal static void AddReleased(Action<MapRelease>? fn)
    {
        if (OnReleased.Add(fn)) EnsureClient();
    }

    internal static void RemoveReleased(Action<MapRelease>? fn) => OnReleased.Remove(fn);

    // ui.gameUiFrame publishes the screen and runs UiTick at priority 0, then
    // publishes this frame's menu at 90. Return both the menu generation and the
    // frame kiln.map observed so EquipmentPanel can handle the priority 0..90
    // handoff without dropping active visits or allowing unconfirmed picks.
    internal static (ulong Generation, ulong Frame) CharacterMenu()
    {
        if (MapNative.ReadState(out _) is not { Menu: true, Closing: false, KilnClosing: false,
                Tab: (uint)MapMenuTab.Character, Frame: > 0, Generation: > 0 } s ||
            (s.Flags & MapNative.StateInGame) != 0)
            return default;
        return (s.Generation, s.Frame);
    }

    // The opening HUD is not the selected tab. The map key may report
    // ScreenStandalone even though the tabbed menu is also drawing.
    internal static EquipmentOverlayHost.Menu OverlayMenu() => OverlayMenuFrom(MapNative.ReadState(out _));

    internal static EquipmentOverlayHost.Menu OverlayMenuFrom(MapStateData? state)
    {
        if (state is not { Menu: true, Closing: false, KilnClosing: false,
                Pending: 0, Frame: > 0, Generation: > 0, Session: > 0 and <= uint.MaxValue } s ||
            (s.Flags & MapNative.StateInGame) != 0 || !s.Has(MapNative.OpOpenMenu) ||
            MapControl.Open != 0 || MapPopup.IsOpen || !Queue.IsEmpty)
            return default;
        var tab = (MapMenuTab)s.Tab switch
        {
            MapMenuTab.Character => HudScreen.Character,
            MapMenuTab.Inventory => HudScreen.Backpack,
            MapMenuTab.Map => HudScreen.Map,
            MapMenuTab.Journal => HudScreen.Journal,
            MapMenuTab.Crafting => HudScreen.PlayerCrafting,
            MapMenuTab.Skills => HudScreen.SkillTree,
            MapMenuTab.Social => HudScreen.Social,
            _ => HudScreen.Invalid
        };
        if (tab == HudScreen.Invalid || (s.Open
                ? tab != HudScreen.Map || s.Screen is not (MapNative.ScreenStandalone or MapNative.ScreenMenuTab)
                : s.Screen != MapNative.ScreenNone)) return default;
        return new(tab, s.Frame, (uint)s.Session, s.Generation);
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _started = _clientStarted = false;
        }
        OnClicked.Clear();
        OnReleased.Clear();
        MapReleases.ResetForTests();
        MapActionHold.Cancel();
        MapGameMenu.ResetForTests();
        _listener = null;
        Queue.Clear();
        _dispatchPosted = 0;
    }
}

/// <summary>Started by Kiln (ServiceTick.AutoStart) at its first service tick: kiln:map is open before anyone joins, the
/// rows are there before a mod asks, and a client listens for map presses from the start.</summary>
internal static class MapStartup
{
    static MapStartup()
    {
        MapCaps.Rows.Ensure();
        MapRuntime.EnsureStarted();
        EquipmentPanel.CharacterTab = MapRuntime.CharacterMenu;
        MenuRoutes.Start();
    }
}
