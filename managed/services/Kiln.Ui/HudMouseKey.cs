// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>An open window that takes part in the shared HUD key. Since Kiln 1.0.</summary>
/// <param name="ModId">The mod that opened it.</param>
/// <param name="DisplayName">The window's visible title, or "Window" if it has none.</param>
public sealed record HudMousePanel(string ModId, string DisplayName);

public static partial class Hud
{
    /// <summary>True while the player has freed the mouse for the open <see cref="UiWindowOptions.HudMouse"/>
    /// panels, including in toggle mode. False on a server. Since Kiln 1.0.</summary>
    [ClientOnly, AnyThread]
    public static bool MouseActive => HudMouseKey.Active;

    /// <summary>All open panels that use the shared HUD key, even between presses, in registration order.
    /// A snapshot without window handles. Empty on a server. Since Kiln 1.0.</summary>
    [ClientOnly, AnyThread]
    public static IReadOnlyList<HudMousePanel> MousePanels => GameInputShare.NotAClient ? [] :
        UiEngine.Windows.Where(HudMouseKey.Participates).Select(w => new HudMousePanel(w.OwnerId, w.DisplayName)).ToArray();

    /// <summary>True when the shared HUD key frees the mouse, false when the game gets it back. Runs on the
    /// thread that noticed the change, which can be a window or input thread. Unloading removes your handlers.
    /// Since Kiln 1.0.</summary>
    public static event Action<bool>? MouseChanged
    {
        add => HudMouseKey.Changed.Add(value);
        remove => HudMouseKey.Changed.Remove(value);
    }
}

// One ordinary Keys action. Only matching presses look for windows. No tick, frame subscription or additional
// input listener. A share is Kiln's, with no Window of its own: Escape leaves all the participating HUDs open.
internal static class HudMouseKey
{
    internal const string Id = "kiln.hudMouse";
    internal static readonly OwnedList<Action<bool>> Changed = new("Hud.MouseChanged");
    internal static KeyBinding? Binding { get; private set; }
    internal static Func<bool> InPlay = static () => UiNative.HasGameUi && !Ui.MenuOpen &&
        !UiNative.ModKeysBlocked() && NavigationVisit.PlayHud(Ui.Screens.Current);

    private static readonly object Gate = new();
    private static volatile GameInputShare? _share;
    private static GameInputShare? _awaitingFocus;
    private static long _attempt;
    private static readonly Queue<bool> Changes = new();
    private static bool _notifying;
    internal static bool Active => _share is { Active: true };

    internal static KeyBinding Register()
    {
        var key = KeyBindings.RegisterSlots(Id, "F2", new Dictionary<string, string> { ["controller"] = "Pad:LS+RS" },
            () => Press(false));
        key.OnRelease = Release;
        if (Binding == null) KilnText.Changed += Words;
        Binding = key;
        Words();
        return key;
    }

    // The Keys page can lay out both parts. Single-line surfaces (including the classic tab) use the whole name.
    internal static string Title => KilnText.T("hudmouse.key");
    internal static string Subtitle => KilnText.T("hudmouse.mode");
    internal static string DisplayName => KeysModel.Named(Title, Subtitle);

    internal static void Words()
    {
        if (Binding is not { Disposed: false } key) return;
        key.Description = DisplayName;
        key.Help = KilnText.T(KeyBindings.HudMouseToggle ? "hudmouse.toggle_help" : "hudmouse.hold_help");
    }

    internal static string ModeLabel => KilnText.T(KeyBindings.HudMouseToggle ? "hudmouse.use_hold" : "hudmouse.use_toggle");

    internal static void SwitchMode()
    {
        KeyBindings.HudMouseToggle = !KeyBindings.HudMouseToggle;
        KeyBindings.SaveSoon();
        Words();
        _share?.Dispose();
    }

    internal static bool Participates(UiWindow w) => w.Options.HudMouse && !w.Options.Interactive &&
        w.Open && !w.Disposed && w.Owner is not { Alive: false };

    internal static bool AcceptsInput(UiWindow w) => w.Options.HudMouse && Active && Participates(w);

    // Passive windows are already on screen, so ImGui's focus-on-appearance never runs. Focus the
    // first participating window on a pad press, once. Navigation after that belongs to the player.
    internal static bool TakeFocus() => _share is { Active: true } share &&
        Interlocked.CompareExchange(ref _awaitingFocus, null, share) == share;

    internal static bool CanPress() => UiEngine.Windows.Any(Participates) && InPlay() && UiNative.InputHasShares;

    // As for other bindings, a controller press runs on the next UI tick. Check the HUD again before taking it.
    internal static void PadPress()
    {
        if (Binding is { Disposed: false } b && (b.IsDown || KeyBindings.HudMouseToggle) && CanPress()) Press(true);
    }

    private static void Press(bool pad)
    {
        GameInputShare? close;
        lock (Gate)
        {
            close = _share;
            if (close != null)
            {
                if (!KeyBindings.HudMouseToggle) return;
            }
            else
            {
                if (!UiEngine.Windows.Any(Participates)) return;  // the last panel closed during the key dispatch
                var attempt = ++_attempt;
                var share = GameInputShare.ForHud(pad, _ => Ended(attempt));
                if (!share.Active) return;
                if (pad) _awaitingFocus = share;
                _share = share;
                Changes.Enqueue(true);
            }
        }
        // Neither a native release (it may wait for an end callback) nor a mod callback runs under Gate.
        if (close != null) close.Dispose();
        else Notify();
    }

    // During a mouse share the native key router marks the mouse alone captured. A second click on the
    // assigned side or middle button must still be able to switch it off, without firing other mouse bindings.
    internal static bool ToggleOffFromMouse(uint vk, KeyMods mods)
    {
        if (_share is not { Active: true } share || !KeyBindings.HudMouseToggle ||
            Binding is not { Enabled: true, Disposed: false } key || !key.Matches(vk, 0, mods, false) ||
            UiNative.ReadStatus() is { Capturing: 1 }) return false;
        share.Dispose();
        return true;
    }

    private static void Release()
    {
        if (!KeyBindings.HudMouseToggle && Binding is { IsDown: false }) _share?.Dispose();
    }

    internal static void PanelClosed()
    {
        GameInputShare? close;
        lock (Gate) close = _share;
        if (close != null && !UiEngine.Windows.Any(Participates)) close.Dispose();
    }

    private static void Ended(long attempt)
    {
        lock (Gate)
        {
            // A native end can race the original take and arrive after a later press succeeded.
            if (_share == null || attempt != _attempt) return;
            _share = null;
            _awaitingFocus = null;
            // Focus loss, in particular, can leave a key without a release. It must not prolong the next hold.
            Binding?.ForgetHolds();
            Changes.Enqueue(false);
        }
        Notify();
    }

    // A handler can hide the last window. Everyone must see the start before that end.
    private static void Notify()
    {
        lock (Gate)
        {
            if (_notifying) return;
            _notifying = true;
        }
        while (true)
        {
            bool active;
            lock (Gate)
                if (!Changes.TryDequeue(out active))
                {
                    _notifying = false;
                    return;
                }
            foreach (var (fn, mod) in Changed.Snapshot())
                UiModCalls.Invoke(mod, fn, active, "Hud.MouseChanged");
        }
    }

    // Shared by every participating panel on the render thread. Only format text when a choice changes.
    [ThreadStatic] private static (KeyChord Key, long Layout, int Language, bool Toggle, string? Text) _hint;

    internal static string Hint(KeySlots keys, bool gamepad)
    {
        var key = gamepad && !keys.Pad.IsNone ? keys.Pad : keys.Key;
        if (key.IsNone) return "";
        var layout = key.IsPad ? 0 : KeyLayout.Stamp();
        var language = KilnText.Generation;
        var toggle = KeyBindings.HudMouseToggle;
        if (_hint.Text != null && _hint.Key == key && _hint.Layout == layout && _hint.Language == language && _hint.Toggle == toggle)
            return _hint.Text;
        var label = key.IsPad ? PadKeys.Name(key.VirtualKey, key.Mods)[PadKeys.Prefix.Length..] : KeyLayout.Show(key);
        var text = KilnText.T(toggle ? "hudmouse.press" : "hudmouse.hold", ("key", label));
        _hint = (key, layout, language, toggle, text);
        return text;
    }

    // Outside the panel so even a fixed-size, titleless window keeps all its room. Stay clear of clicks
    // while the mouse is free. The background draw list puts neighbouring windows above the hint.
    internal static void DrawHint(UiDraw ui, float x, float y, float width, float height)
    {
        if (Active || Binding is not { Disposed: false } b || !InPlay()) return;
        var hint = Hint(b.Keys, UiWidgets.Input.Device == UiInputDevice.Gamepad);
        if (hint.Length == 0) return;
        var s = ui.Scale;
        var size = 17 * s;
        var (tw, th) = ui.MeasureText(hint, size);
        var w = tw + 18 * s;
        var h = th + 8 * s;
        var left = Math.Clamp(x + width - w, 0, Math.Max(0, ui.Width - w));
        var top = y + height + h <= ui.Height ? y + height : Math.Max(0, y - h);
        var colors = UiGameLook.Tokens;
        ui.DrawRect(UiLayer.Background, left, top, left + w, top + h, colors[UiToken.Panel].WithAlpha(235), 3 * s);
        ui.DrawRect(UiLayer.Background, left, top, left + w, top + h, colors[UiToken.Edge], 3 * s, Math.Max(1, s));
        ui.DrawText(UiLayer.Background, left + 9 * s, top + 4 * s, hint, colors[UiToken.Gold], size);
    }
}
