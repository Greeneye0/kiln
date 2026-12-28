// SPDX-License-Identifier: MIT
// Map control (GitHub issue 178, widened by the owner 12-02): read the map's screen state, close the map with the game's
// own close, open it, switch the in-game menu's tab, centre it on a world position with the map's own focus and set its
// zoom step (map-178-center). Wraps kiln.map v2 (native/core/abi/services/kiln_map.h): Kiln acts in
// the game's next UI frame and checks the screen again there; the task completes on the game's main thread after that
// frame. Calls are made on the game's main thread (mod ticks, Client.Post, the map's callbacks); elsewhere they refuse.
// Testable: MapNative.StateOverride, MapControl.RequestOverride, MapControl.MainThreadOverride.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>How the game shows its world map. Since 0.2.0-dev.32.11.</summary>
public enum MapScreenKind
{
    /// <summary>The map does not show.</summary>
    None = 0,

    /// <summary>The map the game's map key opens (the in-game menu opened on its map tab as the "Map" screen).</summary>
    Standalone = 1,

    /// <summary>The in-game menu (inventory, journal, ...) switched to its map tab.</summary>
    MenuTab = 2,
}

/// <summary>A tab of the game's in-game menu (the tabbed screen the map is one tab of). Since 0.2.0-dev.32.11.</summary>
public enum MapMenuTab
{
    /// <summary>No tabbed menu shows.</summary>
    None = 0,

    /// <summary>The world map.</summary>
    Map = 1,

    /// <summary>The journal.</summary>
    Journal = 2,

    /// <summary>The player's own crafting.</summary>
    Crafting = 3,

    /// <summary>The inventory (backpack).</summary>
    Inventory = 4,

    /// <summary>The character.</summary>
    Character = 5,

    /// <summary>The skill tree.</summary>
    Skills = 6,

    /// <summary>The players list. Read only for <see cref="Map.SwitchTab"/> and <see cref="Map.OpenMenu"/>.</summary>
    Social = 7,

    /// <summary>A tab this game build has that Kiln does not name.</summary>
    Other = 8,
}

/// <summary>A map control operation. Since 0.2.0-dev.32.11.</summary>
public enum MapOperation
{
    /// <summary><see cref="Map.Close()"/>.</summary>
    Close = 1,

    /// <summary><see cref="Map.Open"/>.</summary>
    Open = 2,

    /// <summary><see cref="Map.SwitchTab"/>.</summary>
    SwitchTab = 3,

    /// <summary><see cref="Map.CenterOn"/>.</summary>
    CenterOn = 4,

    /// <summary><see cref="Map.OpenMenu"/>. Requires both the menu opener and its tab selector.</summary>
    OpenMenu = 6, // native result 5 is fog reveal

    /// <summary><see cref="Map.Select"/>. Since 1.0.</summary>
    Select = 7, // this and the next are answered at the call (map_select), never by a native request

    /// <summary><see cref="Map.ClearSelection"/>. Since 1.0.</summary>
    ClearSelection = 8,
}

/// <summary>Why a map control did nothing. Since 0.2.0-dev.32.11.</summary>
public enum MapControlRefusal
{
    /// <summary>Not refused: it was done.</summary>
    None = 0,

    /// <summary>Not available on this game build or Kiln (<see cref="Map.ControlUnavailableReason"/>), or it went off
    /// after a fault.</summary>
    Unavailable = 1,

    /// <summary>The map (for <see cref="Map.SwitchTab"/>: the in-game menu) does not show.</summary>
    NotOpen = 2,

    /// <summary>Another map screen shows than the one the call named (the player closed it, or opened it again).</summary>
    StaleScreen = 3,

    /// <summary>The client session changed (another world, or back to the main menu).</summary>
    StaleSession = 4,

    /// <summary>Another game screen is up (a chest, a dialogue, the pause menu): the map is not opened over it.</summary>
    Busy = 5,

    /// <summary>A mouse button stayed down (5 seconds): the map was not closed, so no press carries into the game.</summary>
    InputHeld = 6,

    /// <summary>The game did not show it, or did not reach the point Kiln acts at, in its wait (120 UI frames).</summary>
    NotSeen = 7,

    /// <summary>The menu is closing: its tab was not switched.</summary>
    Closing = 8,

    /// <summary>No world's HUD shows (the main menu, loading).</summary>
    NotInGame = 9,

    /// <summary>Called on a dedicated server: the world map is a game client's.</summary>
    NotOnClient = 10,

    /// <summary>Called off the game's main thread (use a mod tick, <c>Client.Post</c> or a map callback).</summary>
    WrongThread = 11,

    /// <summary>Kiln's limit of open map requests (8, every mod together) is reached: try again when one ended.</summary>
    QueueFull = 12,

    /// <summary>No marker on the map fits what <see cref="Map.Select"/> asked for, or the place is outside the map. Since
    /// 1.0.</summary>
    NotOnMap = 13,
}

/// <summary>A handle of one showing of the map (or of the in-game menu): the client session and Kiln's counter of
/// screens. A map control given a handle does nothing once that screen is gone. Since 0.2.0-dev.32.11.</summary>
/// <param name="Session">The client session it showed in.</param>
/// <param name="Generation">Kiln's number of that showing (0: none).</param>
public readonly record struct MapScreen(ulong Session, ulong Generation)
{
    /// <summary>No screen: a control given it acts on whatever shows when Kiln acts.</summary>
    public static MapScreen None => default;

    /// <summary>This is <see cref="None"/>.</summary>
    public bool IsNone => Generation == 0;
}

/// <summary>The map's screen state of the last UI frame: whether the map shows and how, the in-game menu's tab, the
/// map's centre and zoom, and the screen's handle. Since 0.2.0-dev.32.11.</summary>
/// <param name="IsOpen">The map shows.</param>
/// <param name="Screen">How it shows.</param>
/// <param name="Tab">The in-game menu's tab while the tabbed menu shows (also on another tab than the map), else
/// <see cref="MapMenuTab.None"/>.</param>
/// <param name="Handle">The screen that shows (the map, else the in-game menu); <see cref="MapScreen.None"/> before
/// the first UI frame.</param>
public sealed record MapState(bool IsOpen, MapScreenKind Screen, MapMenuTab Tab, MapScreen Handle)
{
    /// <summary>The menu's tab as words for players ("Map", "Journal", ...; "No menu" without one). Kiln's English names
    /// (<see cref="DisplayNameSource.Derived"/>): never null or empty.</summary>
    public string TabDisplayName => Tab switch
    {
        MapMenuTab.None => "No menu",
        MapMenuTab.Other => "Another tab",
        _ => Tab.ToString(),
    };

    /// <summary>The map's menu is closing (Escape, its key, or <see cref="Map.Close()"/>) and fades out.</summary>
    public bool Closing { get; init; }

    /// <summary>The world position at the middle of the map (height 0), or null while it does not show.</summary>
    public WorldPosition? Center { get; init; }

    /// <summary>The map's zoom (the game's UI units per metre), or null while it does not show.</summary>
    public double? Zoom { get; init; }

    /// <summary>The map's zoom step: 0 is its widest view, <see cref="ZoomStepCount"/> - 1 its closest (Kiln orders the
    /// game's steps by scale). Null while the map does not show, or where this game build's zoom steps are not read
    /// (<see cref="CanZoom"/>). Since 0.2.0-dev.32.11.</summary>
    public int? ZoomStep { get; init; }

    /// <summary>How many zoom steps the map has (the game's zoom buttons step through them), or null as for
    /// <see cref="ZoomStep"/>. Since 0.2.0-dev.32.11.</summary>
    public int? ZoomStepCount { get; init; }

    /// <summary>This game build's zoom steps are read here: <see cref="ZoomStep"/> while the map shows, and
    /// <see cref="Map.CenterOn"/> takes a zoom step. Since 0.2.0-dev.32.11.</summary>
    public bool CanZoom { get; init; }

    /// <summary>The game's InGame HUD shows (no screen over the game).</summary>
    public bool InGame { get; init; }

    /// <summary>The UI frame this is of (0: none yet).</summary>
    public ulong Frame { get; init; }
}

/// <summary>The end of a map control: done, or refused with the reason (nothing happened then). Since
/// 0.2.0-dev.32.11.</summary>
/// <param name="Operation">What was asked.</param>
/// <param name="Refusal"><see cref="MapControlRefusal.None"/> when it was done.</param>
/// <param name="Message">What happened, or why not, in words (never null).</param>
public sealed record MapControlResult(MapOperation Operation, MapControlRefusal Refusal, string Message)
{
    /// <summary>It was done.</summary>
    public bool Ok => Refusal == MapControlRefusal.None;

    /// <summary>Why not (the message, else the refusal), or null when it was done.</summary>
    public string? Reason => Ok ? null : Message.Length > 0 ? Message : Refusal.ToString();

    /// <inheritdoc/>
    public override string ToString() => Ok ? $"{Operation}: done ({Message})" : $"{Operation}: {Refusal} ({Reason})";
}

public static partial class Map
{
    /// <summary>The map's screen state of the last UI frame (see <see cref="MapState"/>). A state with nothing open where
    /// Kiln cannot read it (a dedicated server, a kiln-core without kiln.map v2: <see cref="ControlUnavailableReason"/>).
    /// Since 0.2.0-dev.32.11.</summary>
    [AnyThread]
    public static MapState State => MapControl.ReadState();

    /// <summary><paramref name="operation"/> is available on this game build and Kiln. Since 0.2.0-dev.32.11.</summary>
    [AnyThread]
    public static bool CanControl(MapOperation operation) => MapControl.Can(operation, out _);

    /// <summary>Why <paramref name="operation"/> is not available here ("" when it is). Since 0.2.0-dev.32.11.</summary>
    [AnyThread]
    public static string ControlUnavailableReason(MapOperation operation) =>
        MapControl.Can(operation, out var why) ? "" : why;

    /// <summary>Closes the map that shows now, with the game's own close: as if the player pressed Escape (the game's
    /// close sound and fade, then back to the screen before or to the game). Waits until no mouse button is held (5
    /// seconds at most, then <see cref="MapControlRefusal.InputHeld"/>); from the close until the game is back, Kiln keeps
    /// new mouse presses from the game so nothing clicks the fading map or carries into the game's controls. On the
    /// game's main thread; the task completes there after the UI frame Kiln acted in. Since 0.2.0-dev.32.11.</summary>
    [ClientOnly]
    public static Task<MapControlResult> Close() => MapControl.Run(MapOperation.Close, MapScreen.None);

    /// <summary>Closes the map only while <paramref name="screen"/> still shows (a handle from <see cref="State"/> or a
    /// click's <see cref="MapView.Screen"/>): once the player closed that map or opened another, it does nothing
    /// (<see cref="MapControlRefusal.StaleScreen"/> / <see cref="MapControlRefusal.StaleSession"/>). Else as
    /// <see cref="Close()"/>. Since 0.2.0-dev.32.11.</summary>
    [ClientOnly]
    public static Task<MapControlResult> Close(MapScreen screen) => MapControl.Run(MapOperation.Close, screen);

    /// <summary>Opens the map as the game's own UI asks for a screen: <see cref="MapScreenKind.Standalone"/> as the map key
    /// opens it, <see cref="MapScreenKind.MenuTab"/> as the in-game menu on its map tab. From the game's HUD only; while
    /// the in-game menu is up on another tab it switches to the map tab; over another game screen it refuses
    /// (<see cref="MapControlRefusal.Busy"/>). Done when the map shows. On the game's main thread. Since
    /// 0.2.0-dev.32.11.</summary>
    [ClientOnly]
    public static Task<MapControlResult> Open(MapScreenKind kind = MapScreenKind.Standalone) =>
        kind is MapScreenKind.Standalone or MapScreenKind.MenuTab
            ? MapControl.Run(MapOperation.Open, MapScreen.None, kind)
            : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Standalone or MenuTab");

    /// <summary>Opens the in-game menu directly on <paramref name="tab"/> from the game's HUD. If the menu
    /// already shows, selects the tab there. The game reads the chosen tab before drawing its contents.
    /// Call on the game's main thread. Completes after the frame showing that tab. Other game screens
    /// are left alone (<see cref="MapControlRefusal.Busy"/>). <see cref="MapMenuTab.Social"/> is read only
    /// (<see cref="MapControlRefusal.Unavailable"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The tab is None, Other or an undefined value.</exception>
    [ClientOnly]
    public static Task<MapControlResult> OpenMenu(MapMenuTab tab) =>
        tab is >= MapMenuTab.Map and <= MapMenuTab.Social
            ? MapControl.Run(MapOperation.OpenMenu, MapScreen.None, MapScreenKind.MenuTab, tab)
            : throw new ArgumentOutOfRangeException(nameof(tab), tab, "a tab from Map to Skills");

    /// <summary>Switches the in-game menu (also the map key's map) to <paramref name="tab"/>, as the game's own tab keys
    /// do; with <paramref name="screen"/> only while that menu still shows. Not to <see cref="MapMenuTab.Social"/>
    /// (Unavailable: the game offers it only in some sessions). On the game's main thread. Since 0.2.0-dev.32.11.</summary>
    [ClientOnly]
    public static Task<MapControlResult> SwitchTab(MapMenuTab tab, MapScreen screen = default) =>
        tab is >= MapMenuTab.Map and <= MapMenuTab.Social
            ? MapControl.Run(MapOperation.SwitchTab, screen, tab: tab)
            : throw new ArgumentOutOfRangeException(nameof(tab), tab, "a tab from Map to Skills");

    /// <summary>Centres the map that shows on <paramref name="position"/> with the map's own focus, the one the game's
    /// map uses to show a marker: the view glides there (about two thirds of a second) and stays on the map (a position
    /// beyond its edge is kept on the edge; <see cref="WorldPosition.Y"/> is not used). With
    /// <paramref name="zoomStep"/> it also steps the zoom as the map's own zoom buttons do: 0 is the widest view,
    /// <see cref="MapState.ZoomStepCount"/> - 1 the closest (a larger step is the closest); null keeps the player's zoom.
    /// With <paramref name="screen"/> only while that map still shows. Only while the map shows (the map key's map or
    /// the in-game menu's map tab; else <see cref="MapControlRefusal.NotOpen"/>). A zoom step where this build's steps
    /// are not read (<see cref="MapState.CanZoom"/> false) is refused <see cref="MapControlRefusal.Unavailable"/> and
    /// nothing moves. On the game's main thread; the task completes there after the UI frame Kiln acted in. Since
    /// 0.2.0-dev.32.11.</summary>
    /// <exception cref="ArgumentException"><paramref name="position"/>'s X or Z is not a finite number.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="zoomStep"/> is negative.</exception>
    [ClientOnly]
    public static Task<MapControlResult> CenterOn(WorldPosition position, int? zoomStep = null, MapScreen screen = default)
    {
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Z))
            throw new ArgumentException("X and Z must be finite numbers", nameof(position));
        if (zoomStep is < 0) throw new ArgumentOutOfRangeException(nameof(zoomStep), zoomStep, "0 or more (0: the widest view)");
        return MapControl.Run(MapOperation.CenterOn, screen, position: position, zoomStep: zoomStep);
    }
}

internal static unsafe class MapControl
{
    /// <summary>Tests: the native request instead of kiln.map's (owner, request -> rc, id; owner 0 = Kiln.Map's own); the
    /// done callback is the pending's own.</summary>
    internal static Func<ulong, MapNative.Request, Action<MapNative.Result>, (int Rc, ulong Id)>? RequestOverride;

    /// <summary>Tests: on the game's main thread.</summary>
    internal static Func<bool>? MainThreadOverride;

    private static readonly object Lock = new();
    private static readonly Dictionary<long, Pending> Pendings = new();
    private static readonly HashSet<ModContext> Watched = new();  // mods whose unload cancels their requests (once each)
    private static long _next;
    private static ulong _owner;

    private sealed class Pending(ModContext? mod, MapOperation op)
    {
        public readonly ModContext? Mod = mod;
        public readonly MapOperation Op = op;
        public readonly TaskCompletionSource<MapControlResult> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static int Open { get { lock (Lock) return Pendings.Count; } }

    private static bool OnMainThread() => MainThreadOverride?.Invoke() ?? (Client.Available && Client.IsClientThread);

    private static bool IsClient() => MapRuntime.IsClientOverride?.Invoke() ?? (Client.Available && Client.IsClient);

    internal static MapState ReadState()
    {
        if (!IsClient()) return new MapState(false, MapScreenKind.None, MapMenuTab.None, MapScreen.None);
        MapRuntime.EnsureClient();
        var s = MapNative.ReadState(out _);
        if (s is null) return new MapState(false, MapScreenKind.None, MapMenuTab.None, MapScreen.None);
        var view = s.Open ? MapRuntime.CurrentView() : null;
        return new MapState(s.Open, (MapScreenKind)Math.Min(s.Screen, 2u), TabOf(s.Tab),
            s.Generation != 0 ? new MapScreen(s.Session, s.Generation) : MapScreen.None)
        {
            Closing = s.Closing,
            Center = view?.Center,
            Zoom = view?.Zoom,
            ZoomStep = s.Open && s.ZoomStep >= 0 && s.ZoomSteps > 0 ? s.ZoomStep : null,
            ZoomStepCount = s.Open && s.ZoomStep >= 0 && s.ZoomSteps > 0 ? (int)s.ZoomSteps : null,
            CanZoom = s.Zoom,
            InGame = (s.Flags & MapNative.StateInGame) != 0,
            Frame = s.Frame,
        };
    }

    /// <summary><see cref="ReadState"/>'s <see cref="MapState.Tab"/> alone (Kiln.Blocks' game.menuTab, on the tick and at a key
    /// press on the window or pad-poll thread): kiln.map's copy of the last UI frame, read as <see cref="MapRuntime.CharacterMenu"/>
    /// reads it. It does not start the map's clicks (<see cref="MapRuntime.EnsureClient"/>: the press listener, the client step)
    /// or read the view, which a pack that only asks for the tab needs neither of. kiln.map plans its hooks at this first read.</summary>
    internal static MapMenuTab ReadTab() =>
        IsClient() && MapNative.ReadState(out _) is { } s ? TabOf(s.Tab) : MapMenuTab.None;

    internal static MapMenuTab TabOf(uint tab) => tab <= 8 ? (MapMenuTab)tab : MapMenuTab.Other;

    /// <summary>Kiln's Map.Close runs: the press listener keeps mouse presses from the game (window thread).</summary>
    internal static bool TakesPresses()
    {
        try { return MapNative.ReadState(out _) is { KilnClosing: true }; }
        catch { return false; }
    }

    internal static bool Can(MapOperation op, out string why)
    {
        if (!Enum.IsDefined(op)) { why = $"{(int)op} is not a MapOperation"; return false; }
        if (!IsClient()) { why = "the world map is a game client's"; return false; }
        if (op is MapOperation.Select or MapOperation.ClearSelection) return MapHoldRuntime.Read(MapHoldNative.KindPoint, out _, out why);
        MapRuntime.EnsureClient();
        var s = MapNative.ReadState(out var reason);
        if (s is null) { why = reason.Length > 0 ? reason : "kiln.map is not available"; return false; }
        if (s.Has((uint)op)) { why = ""; return true; }
        if (op == MapOperation.OpenMenu && s.Has(MapNative.OpOpen) && s.Has(MapNative.OpSwitchTab))
        {
            why = "this kiln-core does not support OpenMenu";
            return false;
        }
        why = s.Reason.Length > 0 ? s.Reason : $"{op} is not available on this game build";
        return false;
    }

    private static Task<MapControlResult> Refuse(MapOperation op, MapControlRefusal why, string text) =>
        Task.FromResult(new MapControlResult(op, why, text));

    internal static Task<MapControlResult> Run(MapOperation op, MapScreen screen, MapScreenKind kind = MapScreenKind.None,
        MapMenuTab tab = MapMenuTab.None, WorldPosition position = default, int? zoomStep = null)
    {
        // asked first, so a late call is logged whatever it is refused for below; calls are the main thread's
        var late = !ModContext.TryCallerOrRetired($"Map.{op}", out var mod);
        if (!IsClient()) return Refuse(op, MapControlRefusal.NotOnClient, "the world map is a game client's");
        if (!OnMainThread())
            return Refuse(op, MapControlRefusal.WrongThread,
                "call it on the game's main thread (a mod tick, Client.Post or a map callback)");
        if (!Can(op, out var why)) return Refuse(op, MapControlRefusal.Unavailable, why);
        if (op is MapOperation.SwitchTab or MapOperation.OpenMenu && tab == MapMenuTab.Social)
            return Refuse(op, MapControlRefusal.Unavailable, "the game offers its Social tab only in some sessions: not switched to");
        if (op == MapOperation.CenterOn && zoomStep is not null && MapNative.ReadState(out _) is { Zoom: false } st)
            return Refuse(op, MapControlRefusal.Unavailable, "this game build's zoom steps are not read here, so nothing "
                + "was moved (centre without a zoom step, or see Map.State.CanZoom)" + (st.Reason.Length > 0 ? $": {st.Reason}" : ""));
        if (late) return Refuse(op, MapControlRefusal.Unavailable, "the mod has unloaded");
        if (mod is { Alive: false })
        {
            ModContext.LateCall($"Map.{op}", mod);
            return Refuse(op, MapControlRefusal.Unavailable, "the mod is unloading");
        }
        var q = new MapNative.Request
        {
            Size = (uint)sizeof(MapNative.Request),
            Op = (uint)op,
            Session = screen.Session,
            Generation = screen.Generation,
            Screen = kind == MapScreenKind.MenuTab ? MapNative.ScreenMenuTab : MapNative.ScreenStandalone,
            Tab = (uint)tab,
            X = position.X,
            Z = position.Z,
            ZoomStep = zoomStep ?? -1,
        };
        var p = new Pending(mod, op);
        var key = Interlocked.Increment(ref _next);
        lock (Lock) Pendings[key] = p;
        if (!Watch(mod))
        {
            lock (Lock) Pendings.Remove(key);
            ModContext.LateCall($"Map.{op}", mod);
            return Refuse(op, MapControlRefusal.Unavailable, "the mod has unloaded");
        }
        // the mod's own native owner: the host revokes it at the mod's unload and kiln.map then ends its open requests
        // without acting (a close, open or tab switch of a mod that is gone never happens a frame later); 0 = Kiln.Map's
        var owner = mod is { Owner: not 0 } ? mod.Owner : 0ul;
        int rc;
        ulong id;
        if (RequestOverride is { } o)
        {
            (rc, id) = o(owner, q, r => Finish(key, r));
        }
        else
        {
            var t = MapNative.T2;
            if (t == null)
            {
                lock (Lock) Pendings.Remove(key);
                return Refuse(op, MapControlRefusal.Unavailable, "kiln.map v2 is not here");
            }
            ulong got = 0;
            rc = t->Ask(owner != 0 ? owner : Owner(), &q, &OnDone, (void*)key, &got);
            id = got;
        }
        if (rc == MapNative.Ok && id != 0) return p.Tcs.Task;
        lock (Lock) Pendings.Remove(key);
        return rc switch
        {
            MapNative.BufferTooSmall => Refuse(op, MapControlRefusal.QueueFull,
                "8 map requests are open already (every mod together): try again when one ended"),
            MapNative.WrongThread => Refuse(op, MapControlRefusal.WrongThread, "not the game's main thread"),
            MapNative.Unavailable => Refuse(op, MapControlRefusal.Unavailable,
                Can(op, out var w) ? $"{op} is not available here" : w),
            MapNative.Revoked => Refuse(op, MapControlRefusal.Unavailable, "the mod is unloading"),
            _ => Refuse(op, MapControlRefusal.Unavailable, $"kiln.map refused the request ({rc})"),
        };
    }

    // Kiln.Map's own native owner, for requests made outside a mod (a mod's go with the mod's own owner).
    private static ulong Owner()
    {
        if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.map");
        return _owner;
    }

    // A mod's unload cancels its open requests' tasks (one cleanup per mod, not one per request). False: the mod went
    // since the caller check, so no cleanup would run for it, and nothing is to be asked.
    private static bool Watch(ModContext? mod)
    {
        if (mod is null) return true;
        lock (Lock)
        {
            if (Watched.Contains(mod)) return !mod.Gone;
            if (!mod.TryOnRetiring(() => Retire(mod))) return false;
            Watched.Add(mod);
        }
        return true;
    }

    private static void Retire(ModContext mod)
    {
        List<Pending> gone = [];
        lock (Lock)
        {
            Watched.Remove(mod);
            foreach (var (k, p) in Pendings.ToArray())
                if (ReferenceEquals(p.Mod, mod)) { Pendings.Remove(k); gone.Add(p); }
        }
        foreach (var p in gone) p.Tcs.TrySetCanceled();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDone(MapNative.Result* r, void* user)
    {
        try
        {
            if (r != null && r->Size >= sizeof(MapNative.Result)) Finish((long)user, *r);
        }
        catch (Exception e)
        {
            MapCalls.Log(LogLevel.Error, $"a map control's result could not be delivered: {e.Message}");
        }
    }

    internal static MapControlRefusal RefusalOf(uint why) => why is >= 1 and <= 9 ? (MapControlRefusal)why : MapControlRefusal.NotSeen;

    private static void Finish(long key, MapNative.Result r)
    {
        Pending? p;
        lock (Lock)
        {
            if (!Pendings.Remove(key, out p)) return;  // the mod unloaded first
        }
        var text = MapNative.TextOf(r.Reason, MapNative.ReasonBytes);
        var refusal = r.Status == MapNative.Done ? MapControlRefusal.None : RefusalOf(r.Why);
        p.Tcs.TrySetResult(new MapControlResult(p.Op, refusal, text));
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            Pendings.Clear();
            Watched.Clear();
        }
        RequestOverride = null;
        MainThreadOverride = null;
    }
}
