// SPDX-License-Identifier: MIT
// Kiln's map menu on the screen: one Kiln.Ui window at the cursor while a menu is open (no title, sized to its rows,
// interactive). Drawn by Kiln's overlay from the menu built on the main thread; it runs no mod code. Choosing a row closes
// it and hands the row back to the main thread (Client.Post), where the entry's OnSelect, its map action and its OnResult
// run as their mod. It closes on a click outside it, on "Cancel", when the map closes, and when another menu opens.
using System.Numerics;

namespace Kiln;

internal static class MapPopup
{
    private sealed class Open_
    {
        public required MapClick Click;
        public required IReadOnlyList<MapMenuItem> Items;
        public IReadOnlyList<MapMenuItem>? Next;  // rows that came later (a server's offer's submenu): the next frame takes them
        public readonly Stack<MapMenuItem> Path = new();  // the submenus walked into
        public bool HeldLast = true;                       // a button already held when it opened is not a click outside
        public volatile bool Closing;
    }

    private static readonly object Lock = new();
    private static UiWindow? _window;
    private static Open_? _open;

    /// <summary>Tests: what a choice does instead of posting it (null = Client.Post through the transport).</summary>
    internal static Action<MapClick, MapMenuItem>? ChosenOverride;

    internal static bool IsOpen
    {
        get
        {
            lock (Lock) return _open is { Closing: false };
        }
    }

    internal static IReadOnlyList<MapMenuItem>? Items
    {
        get
        {
            lock (Lock) return _open is { } o ? Volatile.Read(ref o.Next) ?? o.Items : null;
        }
    }

    /// <summary>The open menu of <paramref name="click"/> gets <paramref name="items"/> instead of its rows (main thread): a
    /// server's offer's submenu came (MapOfferClient). The overlay's next frame takes them, keeping the submenu the player
    /// is in where it is still there. A menu with no entry left closes. Another click's menu, or none, is left alone.</summary>
    internal static void Update(MapClick click, IReadOnlyList<MapMenuItem> items)
    {
        bool close;
        lock (Lock)
        {
            if (_open is not { Closing: false } o || !ReferenceEquals(o.Click, click)) return;
            close = !items.Any(i => !i.IsHeading);
            if (!close) Volatile.Write(ref o.Next, items);
        }
        if (close) Close();
    }

    /// <summary>Shows <paramref name="items"/> at the click (main thread).</summary>
    internal static void Open(MapClick click, IReadOnlyList<MapMenuItem> items)
    {
        Close();
        var o = new Open_ { Click = click, Items = items };
        lock (Lock) _open = o;
        if (!Ui.Available) return;  // tests, or no overlay: the menu is only a model
        var w = Ui.Window("##kiln-map-menu", ui => Draw(ui, o), new UiWindowOptions
        {
            TitleBar = false, AutoResize = true, Interactive = true, StartOpen = true,
            Position = (click.Pixel.X + 4, click.Pixel.Y + 4),
            Backdrop = false,  // a menu on the game's map: the map stays sharp behind it, from its first frame
        });
        var size = click.View.ClientSize;
        if (size.X > 0 && size.Y > 0)
            w.MoveTo(Math.Clamp((click.Pixel.X + 4) / size.X, 0, 1), Math.Clamp((click.Pixel.Y + 4) / size.Y, 0, 1), 0, 0);
        lock (Lock)
        {
            if (!ReferenceEquals(_open, o))
            {
                w.Dispose();
                return;
            }
            _window = w;
        }
    }

    internal static void Close()
    {
        UiWindow? w;
        lock (Lock)
        {
            if (_open is { } o) o.Closing = true;
            _open = null;
            w = _window;
            _window = null;
        }
        if (w is null) return;
        try { w.Dispose(); }
        catch (Exception e) { MapCalls.Log(LogLevel.Warn, $"closing the map menu: {e.Message}"); }
    }

    /// <summary>The client step: a menu whose map closed goes, and so does one the window closed itself.</summary>
    internal static void Step()
    {
        bool close;
        lock (Lock) close = _open is { } o && (o.Closing || (_window is { } w && !w.Open));
        if (close || (IsOpen && !Map.IsOpen)) Close();
    }

    // ---- the overlay frame (render thread): no mod code ----

    private static void Draw(UiDraw ui, Open_ o)
    {
        if (o.Closing) return;
        if (Interlocked.Exchange(ref o.Next, null) is { } next) TakeNext(o, next);
        var level = o.Path.Count > 0 ? o.Path.Peek().Children : o.Items;
        if (o.Path.Count > 0)
        {
            ui.TextDisabled(o.Path.Peek().Label);
            if (ui.Selectable("< Back##kiln-map-back")) o.Path.Pop();
            ui.Separator();
        }
        var i = 0;
        foreach (var item in level)
        {
            using var id = ui.Id("kiln-map-" + i++);
            if (item.IsHeading)
            {
                ui.Separator(item.Label);
                continue;
            }
            if (!item.Enabled)
            {
                ui.TextDisabled(item.Label);
                if (item.Reason is { } why && ui.ItemHovered) ui.Tooltip(why);
                continue;
            }
            var label = item.Children.Count > 0 ? item.Label + "  >" : item.Label;
            if (!ui.Selectable(label)) continue;
            if (item.Children.Count > 0)
            {
                o.Path.Push(item);
                continue;
            }
            Choose(o, item);
            return;
        }
        ui.Separator();
        if (ui.Selectable("Cancel##kiln-map-cancel"))
        {
            o.Closing = true;
            return;
        }
        // a click outside the window closes the menu (the game does not get it: Kiln has the input while it is open)
        var held = ui.ButtonHeld(UiMouseButton.Left) || ui.ButtonHeld(UiMouseButton.Right);
        if (held && !o.HeldLast && ui.Pointer is { } p)
        {
            var r = ui.WindowRect;
            if (p.X < r.X || p.Y < r.Y || p.X >= r.X + r.Width || p.Y >= r.Y + r.Height) o.Closing = true;
        }
        o.HeldLast = held;
    }

    /// <summary>The rows that came later (render thread, where the path lives): the submenus walked into are found again
    /// in them, the same row or the offer's new row with the same label; where one is gone the path stops there.</summary>
    private static void TakeNext(Open_ o, IReadOnlyList<MapMenuItem> next)
    {
        var walked = o.Path.Reverse().ToArray();
        o.Items = next;
        o.Path.Clear();
        IReadOnlyList<MapMenuItem> level = next;
        foreach (var old in walked)
        {
            var found = level.FirstOrDefault(i => ReferenceEquals(i, old))
                ?? level.FirstOrDefault(i => i.Offer is { } k && k == old.Offer && i.Label == old.Label && i.Children.Count > 0);
            if (found is null) break;
            o.Path.Push(found);
            level = found.Children;
        }
    }

    private static void Choose(Open_ o, MapMenuItem item)
    {
        o.Closing = true;
        if (ChosenOverride is { } t)
        {
            t(o.Click, item);
            return;
        }
        MapRuntime.Transport.PostClient(() =>
        {
            Close();
            Select(o.Click, item);
        });
    }

    /// <summary>The chosen entry (main thread): its OnSelect, then its map action, then its OnResult, each as its mod.</summary>
    internal static void Select(MapClick click, MapMenuItem item)
    {
        if (item.Entry is not { } e) return;
        if (e.OnSelect is { } f) MapCalls.Invoke(item.Owner, () => f(click), "a map menu entry's OnSelect", item.ModId);
        if (e.Action is not { } action) return;
        MapActionClient.Run(item.ModId, action, click, e.Argument).ContinueWith(t =>
        {
            var r = t.IsCompletedSuccessfully ? t.Result : MapActionResult.Fail("the map action failed");
            MapRuntime.Transport.PostClient(() => Answered(item, e, r));
        }, TaskScheduler.Default);
    }

    internal static void Answered(MapMenuItem item, MapMenuEntry e, MapActionResult r)
    {
        if (e.OnResult is { } on)
        {
            MapCalls.Invoke(item.Owner, () => on(r), "a map menu entry's OnResult", item.ModId);
            return;
        }
        if (Toast(item, r) is not { } t || !Ui.Available) return;
        Hud.Toast(t.Text, t.Kind);
    }

    /// <summary>The toast Kiln shows for an answer when no mod's OnResult takes it, or null. A server's offer (no mod here to
    /// show it: MapActions.Offer) also shows an ok's message, as the server wrote it.</summary>
    internal static (string Text, ToastKind Kind)? Toast(MapMenuItem item, MapActionResult r)
    {
        if (r.Ok) return item.Offer is not null && r.Message is { Length: > 0 } m ? (m, ToastKind.Success) : null;
        return ($"{item.Label}: {r.Reason}", r.Status == MapActionStatus.Refused ? ToastKind.Warning : ToastKind.Error);
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _open = null;
            _window = null;
        }
        ChosenOverride = null;
    }

    // tests: the open menu's state
    internal static MapClick? OpenClick
    {
        get
        {
            lock (Lock) return _open?.Click;
        }
    }

    internal static Vector2? OpenAt => OpenClick?.Pixel;
}
