// SPDX-License-Identifier: MIT
// The Kiln shell's hint bar, without drawing: which hints show for the device the player used last, in the mock's order
// (Sections, Move, the page's own, Choose, Back), with the keyboard's key caps or the pad's glyphs (DESIGN.md "Controller
// and feedback"; the mock's ui.js footer()). The actions are kiln.ui.widgets' KILN_UI_HINT_* (kiln_ui_widgets.h), so a
// hint maps 1:1 onto the widget set's hint bar. Also the last-device rule where kiln.ui.widgets' input snapshot is not live.
// Render thread only.

namespace Kiln;

/// <summary>A hint's action: the same numbers as kiln.ui.widgets' <c>KILN_UI_HINT_*</c>.</summary>
internal enum ShellHintAction : uint
{
    /// <summary>A / Cross; Enter.</summary>
    Confirm = 0,
    /// <summary>B / Circle; Esc.</summary>
    Back = 1,
    /// <summary>X / Square (a mod's Settings, clear a search); a page-given key.</summary>
    Alt = 2,
    /// <summary>Y / Triangle; Ctrl+F.</summary>
    Search = 3,
    /// <summary>LB / L1; Q.</summary>
    Prev = 4,
    /// <summary>RB / R1; E.</summary>
    Next = 5,
    /// <summary>LT / L2.</summary>
    Lt = 6,
    /// <summary>RT / R2.</summary>
    Rt = 7,
    /// <summary>D-pad / left stick; arrow keys.</summary>
    Move = 8,
    /// <summary>Right stick; mouse wheel or arrows.</summary>
    Scroll = 9,
    /// <summary>Menu / Options; Insert.</summary>
    Menu = 10,
    /// <summary>View / Create; Tab.</summary>
    View = 11,
}

/// <summary>One hint: its action, its words, and the keyboard's key caps (space-separated legends, "Ctrl F"; empty: the
/// action's own). <paramref name="With"/>: a second action whose glyph shows beside the first (Sections: LB + RB).</summary>
internal readonly record struct ShellHint(ShellHintAction Action, string Label, string Key = "", bool Disabled = false,
    ShellHintAction? With = null)
{
    /// <summary>The key caps to draw for the keyboard: <see cref="Key"/>, else the action's default legends.</summary>
    public string[] Caps => (Key.Length > 0 ? Key : ShellHints.DefaultKey(Action, With)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>The hints a page adds for a frame (reused; cleared by the shell before it asks the page).</summary>
internal sealed class ShellHintList
{
    private readonly List<ShellHint> _items = [];

    public int Count => _items.Count;

    public ShellHint this[int i] => _items[i];

    /// <summary>Adds a hint.</summary>
    public ShellHintList Add(ShellHintAction action, string label, string key = "", bool disabled = false)
    {
        _items.Add(new ShellHint(action, label, key, disabled));
        return this;
    }

    /// <summary>Adds a hint.</summary>
    public ShellHintList Add(in ShellHint hint)
    {
        _items.Add(hint);
        return this;
    }

    public void Clear() => _items.Clear();

    internal IEnumerable<ShellHint> Items => _items;
}

/// <summary>The words of the shell's own hints (localized by the shell; tests give plain ones).</summary>
internal readonly record struct ShellHintWords(string Sections, string Move, string Choose, string Back);

/// <summary>The hint bar's rules.</summary>
internal static class ShellHints
{
    /// <summary>The keyboard legends of an action (space-separated caps).</summary>
    public static string DefaultKey(ShellHintAction a, ShellHintAction? with = null)
    {
        var k = a switch
        {
            ShellHintAction.Confirm => "Enter",
            ShellHintAction.Back => "Esc",
            ShellHintAction.Search => "Ctrl F",
            ShellHintAction.Prev => "Q",
            ShellHintAction.Next => "E",
            ShellHintAction.Move => "← ↑ → ↓",
            ShellHintAction.Scroll => "↑ ↓",
            ShellHintAction.Menu => "Insert",
            ShellHintAction.View => "Tab",
            _ => "",
        };
        return with is { } w ? k + " " + DefaultKey(w) : k;
    }

    /// <summary>The bar, left to right: Sections (LB RB / Q E), Move (controller only), the page's or the modal's hints,
    /// Choose, Back. A modal's hints replace the page's and Move (a modal traps input). A page hint for Confirm or Back
    /// replaces the shell's own (its words win, its place stays at the end). Sections shows dimmed while it does nothing:
    /// a modal is up, or the page holds the keys (<paramref name="held"/>: a text field, a key capture, whose own Q / E and
    /// LB / RB they are then; ShellKeys.Steps), as plates 03 and 11 keep it in the bar.</summary>
    public static IReadOnlyList<ShellHint> Compose(ShellDevice device, ShellHintList page, ShellHintWords words, bool modal = false,
        bool held = false)
    {
        var bar = new List<ShellHint>(page.Count + 4);
        ComposeInto(bar, device, page, words, modal, held);
        return bar;
    }

    /// <summary><see cref="Compose"/> into <paramref name="bar"/> (cleared first): the shell's frames reuse one list.</summary>
    public static void ComposeInto(List<ShellHint> bar, ShellDevice device, ShellHintList page, ShellHintWords words, bool modal,
        bool held = false)
    {
        bar.Clear();
        ShellHint? confirm = null, back = null;
        bar.Add(new ShellHint(ShellHintAction.Prev, words.Sections, Disabled: modal || held, With: ShellHintAction.Next));
        if (device == ShellDevice.Gamepad && !modal) bar.Add(new ShellHint(ShellHintAction.Move, words.Move));
        for (var i = 0; i < page.Count; i++)
        {
            var h = page[i];
            if (h.Action == ShellHintAction.Confirm) confirm = h;
            else if (h.Action == ShellHintAction.Back) back = h;
            else if (h.Action == ShellHintAction.Move && device == ShellDevice.Gamepad && !modal) continue;  // already there
            else bar.Add(h);
        }
        bar.Add(confirm ?? new ShellHint(ShellHintAction.Confirm, words.Choose));
        bar.Add(back ?? new ShellHint(ShellHintAction.Back, words.Back));
    }

    /// <summary>The bar as kiln.ui.widgets' hints (<see cref="UiDraw.HintBar"/>) into <paramref name="into"/> (cleared first):
    /// a paired hint (Sections) is its first action with no words, then its second with the words; key legends join their
    /// caps with "+" ("Ctrl F" -> "Ctrl+F"), the action's own key when empty. Returns, per widget hint, the index of the
    /// shell hint it came from.</summary>
    public static int[] ToWidgets(IReadOnlyList<ShellHint> bar, List<UiHint> into)
    {
        var owner = new List<int>(bar.Count + 1);
        ToWidgetsInto(bar, into, owner);
        return owner.ToArray();
    }

    /// <summary><see cref="ToWidgets"/> into reused lists: <paramref name="owner"/> gets, per widget hint, its shell hint's
    /// index. A single-cap key is used as it is (no string a frame).</summary>
    public static void ToWidgetsInto(IReadOnlyList<ShellHint> bar, List<UiHint> into, List<int> owner)
    {
        into.Clear();
        owner.Clear();
        for (var i = 0; i < bar.Count; i++)
        {
            var h = bar[i];
            if (h.With is { } with)
            {
                into.Add(new UiHint((UiHintAction)h.Action, "", h.Key.Length > 0 ? CapAt(h.Key, 0) : null, h.Disabled));
                owner.Add(i);
                into.Add(new UiHint((UiHintAction)with, h.Label, h.Key.Length > 0 ? CapAt(h.Key, 1) : null, h.Disabled));
                owner.Add(i);
                continue;
            }
            var key = h.Key.Length == 0 ? null : h.Key.Contains(' ') ? string.Join('+', h.Caps) : h.Key;
            into.Add(new UiHint((UiHintAction)h.Action, h.Label, key, h.Disabled));
            owner.Add(i);
        }
    }

    // The legend at `index` of a space-separated key ("Q E": 0 -> "Q"), or null.
    private static string? CapAt(string key, int index)
    {
        if (!key.Contains(' ')) return index == 0 ? key : null;
        var caps = key.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return index < caps.Length ? caps[index] : null;
    }
}

/// <summary>The device the player used last, from what this frame saw (until kiln.ui.widgets' input snapshot carries it):
/// a controller button or stick makes it the controller; a key, a click or the pointer moving makes it the keyboard.</summary>
internal sealed class ShellDeviceTracker
{
    public ShellDevice Device { get; private set; } = ShellDevice.Keyboard;

    /// <summary>Feeds one frame. A snapshot's device (<paramref name="reported"/>, from lane D1's input) wins when given.</summary>
    /// <returns>True when the device changed.</returns>
    public bool Observe(bool padUsed, bool keyboardOrMouseUsed, ShellDevice? reported = null)
    {
        var was = Device;
        if (reported is { } r) Device = r;
        else if (padUsed && !keyboardOrMouseUsed) Device = ShellDevice.Gamepad;
        else if (keyboardOrMouseUsed && !padUsed) Device = ShellDevice.Keyboard;
        return Device != was;
    }
}
