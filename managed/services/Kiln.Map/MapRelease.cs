// SPDX-License-Identifier: MIT
// The end of a press on the map (since 1.0; kiln#453): Map.Released and Map.IsButtonDown. Kiln's listener hears the press
// (MapRuntime.Press) but not the release of a press the game got, so the client step looks at the buttons that are down,
// and only while one is: let go, the map closed (or another one opened, or the world ended), or the game window lost the
// focus. A release waits in the same queue as the clicks and follows its click, once, whatever happens. The public contract
// is docs/kiln/services/map.md "The button came up". Testable: MapReleases.IsDownOverride and WindowOverride.
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>Why a press on the world map is over (<see cref="MapRelease"/>). Since 1.0.</summary>
public enum MapReleaseCause
{
    /// <summary>The player let the button go.</summary>
    LetGo = 0,

    /// <summary>The map closed while the button was down, another map opened, or the world ended.</summary>
    MapClosed = 1,

    /// <summary>The game window lost the focus while the button was down (alt-tab): where the player lets go then is not the
    /// game's.</summary>
    FocusLost = 2,
}

/// <summary>The end of a press on the world map (<see cref="Map.Released"/>). Every <see cref="Map.Clicked"/> has exactly
/// one. Since 1.0.</summary>
/// <param name="Click">The click it ends, as <see cref="Map.Clicked"/> gave it.</param>
/// <param name="Cause">Why it is over.</param>
/// <param name="Position">Where on the map the cursor was then (height 0), or null when it was not on the map, or when the
/// player did not let go (<see cref="Cause"/>).</param>
public sealed record MapRelease(MapClick Click, MapReleaseCause Cause, WorldPosition? Position)
{
    /// <summary>The mouse button.</summary>
    public MapButton Button => Click.Button;
}

public static partial class Map
{
    /// <summary>The mouse button of a <see cref="Clicked"/> came up, on the game's main thread, after that click and exactly
    /// once: also when it comes up outside the map, and when the map closes, the world ends or the game window loses the
    /// focus first (<see cref="MapRelease.Cause"/>). So a drag that starts at a click always gets its end here. The mouse
    /// only, as <see cref="Clicked"/>. Owned by the subscribing mod (removed when it unloads). Since 1.0.</summary>
    /// <seealso cref="IsButtonDown"/>
    /// <seealso cref="Hold"/>
    public static event Action<MapRelease>? Released
    {
        add => MapRuntime.AddReleased(value);
        remove => MapRuntime.RemoveReleased(value);
    }

    /// <summary>The player pressed <paramref name="button"/> on the open map and has not let it go: true from the press until
    /// what <see cref="Released"/> tells of. False for a press that started elsewhere, and on a dedicated server. Kiln
    /// listens for presses from a mod's first click or release handler, or from the first call of this: a button that was
    /// down before reads false. The mouse only. Any thread. Since 1.0.</summary>
    /// <param name="button">The mouse button.</param>
    /// <seealso cref="Released"/>
    [AnyThread]
    public static bool IsButtonDown(MapButton button)
    {
        MapRuntime.EnsureClient();
        return MapReleases.IsDown(button);
    }
}

/// <summary>The presses on the map that are not over yet: at most one for each button.</summary>
internal static class MapReleases
{
    /// <summary>One press. <see cref="Delivered"/> (main thread): its click reached the Clicked handlers.</summary>
    internal sealed class Pressed(MapClick click, nint window)
    {
        public MapClick Click { get; } = click;
        public nint Window { get; } = window;
        public bool Delivered { get; set; }
    }

    /// <summary>Tests: a mouse button is physically down.</summary>
    internal static Func<MapButton, bool>? IsDownOverride;

    /// <summary>Tests: the window in front.</summary>
    internal static Func<nint>? WindowOverride;

    private static readonly Pressed?[] Down = new Pressed?[(int)MapButton.Forward + 1];  // under itself
    private static int _count;

    [DllImport("user32")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32")]
    private static extern nint GetForegroundWindow();

    /// <summary>Some press is not over.</summary>
    internal static bool Any => Volatile.Read(ref _count) != 0;

    /// <summary>A press starts (window thread). The same button's earlier press came up unseen: <paramref name="earlier"/>.</summary>
    internal static Pressed Start(MapClick click, out Pressed? earlier)
    {
        var p = new Pressed(click, Window());
        lock (Down)
        {
            earlier = Down[(int)click.Button];
            Down[(int)click.Button] = p;
            if (earlier is null) _count++;
        }
        return p;
    }

    /// <summary>The presses that are over now, each given once. <paramref name="worldEnded"/>: no client world runs.</summary>
    internal static List<(Pressed Press, MapReleaseCause Cause)> TakeEnded(bool worldEnded)
    {
        var ended = new List<(Pressed, MapReleaseCause)>();
        lock (Down)
        {
            for (var i = 0; i < Down.Length; i++)
            {
                if (Down[i] is not { } p || (worldEnded ? MapReleaseCause.MapClosed : CauseOf(p)) is not { } cause) continue;
                Down[i] = null;
                _count--;
                ended.Add((p, cause));
            }
        }
        return ended;
    }

    internal static bool IsDown(MapButton button)
    {
        if (!Any || !Enum.IsDefined(button)) return false;
        Pressed? p;
        lock (Down) p = Down[(int)button];
        return p is not null && CauseOf(p) is null;
    }

    /// <summary>Why <paramref name="p"/> is over, or null while the button is down on the map it was pressed on.</summary>
    private static MapReleaseCause? CauseOf(Pressed p)
    {
        if (!SameMap(p.Click.View)) return MapReleaseCause.MapClosed;
        if (p.Window != 0 && Window() != p.Window) return MapReleaseCause.FocusLost;
        return Physical(p.Click.Button) ? null : MapReleaseCause.LetGo;
    }

    // the screen state is the last UI frame's however old it is, so a stalled frame ends no drag as the view's age would
    private static bool SameMap(MapView view)
    {
        if (MapNative.ReadState(out _) is not { } s) return MapRuntime.CurrentView() is not null;
        return s.Open && (view.Screen.IsNone || (s.Session == view.Screen.Session && s.Generation == view.Screen.Generation));
    }

    private static nint Window()
    {
        if (WindowOverride is { } o) return o();
        try { return OperatingSystem.IsWindows() ? GetForegroundWindow() : 0; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return 0; }
    }

    // the system tells the physical buttons; a press names the one the player's setting makes of it
    private static bool Physical(MapButton button)
    {
        if (IsDownOverride is { } o) return o(button);
        try
        {
            if (!OperatingSystem.IsWindows()) return false;
            var swapped = GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0;
            var key = button switch
            {
                MapButton.Left => swapped ? 0x02 : 0x01,
                MapButton.Right => swapped ? 0x01 : 0x02,
                MapButton.Middle => 0x04,
                MapButton.Back => 0x05,
                _ => 0x06,
            };
            return (GetAsyncKeyState(key) & 0x8000) != 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    /// <summary>Where on the open map the cursor is, or null.</summary>
    internal static WorldPosition? CursorOnMap() =>
        ClientArea.Cursor() is { } pixel && MapRuntime.CurrentView() is { } view && view.TryScreenToWorld(pixel, out var at) ? at : null;

    internal static void ResetForTests()
    {
        lock (Down)
        {
            Array.Clear(Down);
            _count = 0;
        }
        (IsDownOverride, WindowOverride) = (null, null);
    }
}

/// <summary>The handlers of one map event, each with the mod that added it.</summary>
internal sealed class MapHandlers<T>(string api)
{
    private readonly object _lock = new();
    private volatile (Action<T> Fn, ModContext? Owner)[] _all = [];

    internal int Count => _all.Length;

    /// <summary>False: a late call, nothing was added. A live mod's own thread is that mod's, so its unload takes the
    /// handler out.</summary>
    internal bool Add(Action<T>? fn)
    {
        if (fn is null || !ModContext.TryCaller(api, null, out var owner, fn)) return false;
        lock (_lock)
        {
            // TryOnRetiring refuses a mod that went since: its cleanup would never run, and the handler would stay
            if (owner is not null && !owner.TryOnRetiring(() => Drop(owner)))
            {
                ModContext.LateCall(api, owner);
                return false;
            }
            _all = [.. _all, (fn, owner)];
        }
        return true;
    }

    private void Drop(ModContext owner)
    {
        lock (_lock) _all = _all.Where(h => !ReferenceEquals(h.Owner, owner)).ToArray();
    }

    internal void Remove(Action<T>? fn)
    {
        if (fn is null) return;
        lock (_lock)
        {
            var i = Array.FindLastIndex(_all, h => h.Fn == fn);
            if (i >= 0) _all = _all.Where((_, k) => k != i).ToArray();
        }
    }

    internal void Raise(T value)
    {
        foreach (var (fn, owner) in _all) MapCalls.Invoke(owner, () => fn(value), $"a {api} handler");
    }

    internal void Clear()
    {
        lock (_lock) _all = [];
    }
}
