// SPDX-License-Identifier: MIT
// The Keys page's model (lane C4, plate 03; DESIGN.md "Information architecture": "Group actions by owner and show both
// devices. Capture, cancel, reset, and unbind in context. Protect the menu opener. Show key clashes here, with both affected
// actions."), without drawing: the groups, the two device columns, the clashes, and the "press a key" capture's rules.
//
// A binding has one row with independently selectable slots in each device column. Chat keeps one key across both.
// UiEngine forwards both edges of a captured input. Pad modifiers and a click gesture's lone keyboard modifier bind on
// release. Older pad producers can also use the frame snapshot. Escape and plain B cancel without changing the slot.
//
// An EMF mod's `keybind` setting (EmfKeys.cs) is a row too, though no KeyBinding: one keyboard key, no modifiers, no mouse, no
// controller; its changes go through the setting's own channel (EmfSettingsStore), never keybinds.json. KeysModel.Build takes
// those rows beside the bindings and KeyAction.Emf marks them.
//
// The key of ShroudForge's own window is a row too while that window runs (ShroudForgeMenu.WindowKey): ShroudForge reads the
// keyboard itself, so the key works beside every binding on it. It is only shown here (KeyAction.External), never changed.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface (tones, hint actions)

namespace Kiln;

/// <summary>A key binding column of the Keys page.</summary>
internal enum KeyDevice
{
    Keyboard = 0,
    Controller = 1,
}

/// <summary>One action on the Keys page.</summary>
/// <param name="Id">The binding's id (shown only behind the raw-ID view).</param>
/// <param name="Name">What it does, in words.</param>
/// <param name="Group">Its owner (the binding's category: the mod's name, or Kiln).</param>
/// <param name="Key">The keyboard key or mouse input in use (the Keyboard column), never a controller button; <see cref="Pad"/>
/// is the Controller column's.</param>
/// <param name="Default">The default of the original registration slot.</param>
/// <param name="Menu">The Kiln menu's own key: keyboard only, never unbound.</param>
/// <param name="Enabled">The binding fires (a mod may switch it off).</param>
/// <param name="Window">A window key's mod (<see cref="KeyBinding.WindowOnly"/>); null for every other binding. Window
/// keys accept only keyboard keys, since mouse and controller inputs navigate their windows.</param>
/// <param name="Emf">An EMF mod's keybind setting this row stands for (<see cref="EmfKeyRow"/>); null for every binding. Its
/// <see cref="Key"/> is the setting's key when kiln-emf reads the text as one, else none (the text shows as it is).</param>
internal sealed record KeyAction(string Id, string Name, string Group, KeyChord Key, KeyChord Default, bool Menu, bool Enabled,
    string? Window = null, EmfKeyRow? Emf = null)
{
    /// <summary>The controller button in use (the Controller column): a "Pad:" chord, or None.</summary>
    public KeyChord Pad { get; init; }

    /// <summary>One key for both columns (<see cref="KeyBindings.OneKey"/>): a key in one column replaces the other's.</summary>
    public bool OneKey { get; init; }

    /// <summary>Optional help text for the inspector, resolved in the game's current text language; null when absent or blank.</summary>
    public string? Help { get; init; }

    /// <summary>When the action works, in the game's current text language (<see cref="KeyBinding.ContextLabel"/>); null when
    /// absent or blank. For the eyes only.</summary>
    public string? ContextLabel { get; init; }

    // The HUD key uses its searchable context as the second line of its name.
    internal string? Subtitle => Id == HudMouseKey.Id ? ContextLabel : null;
    internal string PromptName => Subtitle is null ? Name : KeysModel.Named(this);

    /// <summary>The id of the mod that registered the action (an EMF row's mod id), null for Kiln's own actions and plain test
    /// rows: the Keys page's sort orders a group by its first owner's mod (<see cref="PageKeys.SortGroups"/>).</summary>
    internal string? OwnerId { get; init; }

    /// <summary>The <see cref="KeyBinding"/> instance this action came from (0 for menu, EMF, or plain test rows), without retaining the binding.</summary>
    internal long BindingToken { get; init; }

    /// <summary>A key another program reads by itself (ShroudForge's own window): shown and compared, never changed here.</summary>
    internal bool External { get; init; }

    internal KeyScope? Scope { get; init; }
    internal bool ClickModifier { get; init; }
    internal bool AnyModifiers { get; init; }
    internal KeyAssignment[] KeyboardSlots { get; init; } = [];
    internal KeyAssignment[] ControllerSlots { get; init; } = [];
    /// <summary>Kiln's second-key slots of the action (<see cref="KeyAssignment.Second"/>), also the ones that hold no key and so
    /// are not listed above.</summary>
    internal KeyAssignment[] Seconds { get; init; } = [];

    private KeyAssignment[] Slots(KeyDevice d) => d == KeyDevice.Keyboard ? KeyboardSlots : ControllerSlots;
    public int Count(KeyDevice d) => Math.Max(1, Slots(d).Length);
    public KeyAssignment? Slot(KeyDevice d, int index) => (uint)index < Slots(d).Length ? Slots(d)[index] : null;

    /// <summary>The column's second-key slot while it holds no key (the page adds one); null when it has a key, and where
    /// there is none: a click modifier, the chat log, the menu's key, an EMF row, a window key's controller column.</summary>
    public KeyAssignment? FreeSecond(KeyDevice d)
    {
        foreach (var second in Seconds)
        {
            if (second.IsController != (d == KeyDevice.Controller)) continue;
            foreach (var slot in Slots(d))
                if (slot.Id == second.Id) return null;
            return second;
        }
        return null;
    }
    // A column with no slots (the menu, an EMF row, a plain test row) has the action's own key. A cell past a column's slots,
    // where a second key is being added, has none.
    public KeyChord On(KeyDevice d, int index = 0) =>
        Slot(d, index) is { } slot ? slot.Key : Slots(d).Length > 0 ? KeyChord.None : d == KeyDevice.Controller ? Pad : Key;
    public KeyChord DefaultOn(KeyDevice d, int index = 0) =>
        Slot(d, index) is { } slot ? slot.Default
            : Slots(d).Length == 0 && d == KeyDevice.Controller == Default.IsPad ? Default : KeyChord.None;
    public bool Changed => Emf is { } e ? e.Changed :
        KeyboardSlots.Length > 0 ? KeyboardSlots.Any(s => s.IsOverridden) || ControllerSlots.Any(s => s.IsOverridden) :
        Key != DefaultOn(KeyDevice.Keyboard) || Pad != DefaultOn(KeyDevice.Controller);

    /// <summary>This one slot's key is not its default (a cleared default and a filled empty slot too): what the page marks and
    /// "Non-default only" lists. Not <see cref="KeyAssignment.IsOverridden"/>, which stays for a player's choice of the default
    /// key itself (<see cref="Changed"/>: what a reset takes back).</summary>
    public bool Differs(KeyDevice d, int index = 0) =>
        Emf is { } e ? d == KeyDevice.Keyboard && e.Changed : On(d, index) != DefaultOn(d, index);

    /// <summary>Any of the action's slots <see cref="Differs(KeyDevice, int)"/>.</summary>
    public bool AnyDiffers
    {
        get
        {
            for (var i = 0; i < Count(KeyDevice.Keyboard); i++)
                if (Differs(KeyDevice.Keyboard, i)) return true;
            for (var i = 0; i < Count(KeyDevice.Controller); i++)
                if (Differs(KeyDevice.Controller, i)) return true;
            return false;
        }
    }

    /// <summary>The column may be captured into (the menu's key is never a controller button).</summary>
    public bool Accepts(KeyDevice d) => !External && (Emf is { } e ? d == KeyDevice.Keyboard && e.Locked is null : !((Menu || ClickModifier || Window is not null) && d == KeyDevice.Controller));

    /// <summary>The Keyboard column only: the other one says so and takes no focus.</summary>
    public bool KeyboardOnly => Emf is not null || ClickModifier || Window is not null || External;
}

/// <summary>A group of the Keys page: one owner's actions.</summary>
internal sealed record KeyGroup(string Name, IReadOnlyList<KeyAction> Actions)
{
    // An owner reset promises to restore every changed row, including any EMF settings grouped with ordinary bindings.
    public bool CanReset => Actions.Any(a => a.Changed) && !Actions.Any(a => a.Emf?.Locked is not null && a.Changed);
}

/// <summary>The Keys page's model.</summary>
internal static partial class KeysModel
{
    /// <summary>Resolves optional binding help in <paramref name="language"/> (default: <see cref="GameLanguage.Current"/>);
    /// null when absent, empty or whitespace-only.</summary>
    internal static string? HelpOf(UiText? help, string? language = null)
    {
        if (help is null) return null;
        var text = help.For(language ?? GameLanguage.Current);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>Resolves a binding's context label as <see cref="HelpOf"/> does its help, on one line.</summary>
    internal static string? LabelOf(UiText? label, string? language = null) =>
        HelpOf(label, language) is { } text ? string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : null;

    /// <summary>The page's groups: Kiln's first with the menu's key on top, then the other owners by name; each owner's actions
    /// in the order they were registered.</summary>
    public static IReadOnlyList<KeyGroup> Build(IEnumerable<KeyBinding> bindings, KeyChord menuKey, string kiln, string menuName,
        IEnumerable<EmfKeyRow>? emf = null, string? language = null)
    {
        var all = bindings.ToArray();
        var lang = language ?? GameLanguage.Current;
        var texts = new (string? Help, string? Label)[all.Length];
        for (var i = 0; i < all.Length; i++) texts[i] = (HelpOf(all[i].Help, lang), LabelOf(all[i].ContextLabel, lang));
        return Build(all, texts, menuKey, kiln, menuName, emf);
    }

    /// <summary>The page's groups from bindings paired with their already-resolved help texts and context labels (one snapshot
    /// per binding).</summary>
    internal static IReadOnlyList<KeyGroup> Build(IReadOnlyList<KeyBinding> bindings, IReadOnlyList<(string? Help, string? Label)> texts, KeyChord menuKey,
        string kiln, string menuName, IEnumerable<EmfKeyRow>? emf = null) =>
        BuildCore(bindings.Select((b, i) => (b.Id, b.Description, b.Category, b.Keys, b.Default, b.Enabled,
            b.WindowOnly ? b.Owner?.Info.Id ?? "kiln" : null, texts[i], b.Token, b.Scope, b.ClickModifier, b.AnyModifiers, b.Owner?.Info.Id,
            b.Defaults.Where(s => s.Second).ToArray())), menuKey, kiln, menuName, emf);

    /// <summary>Build the same groups from plain rows for the tests: each row's one key on its device (the other column
    /// Unbound).</summary>
    public static IReadOnlyList<KeyGroup> Build(IEnumerable<(string Id, string Description, string Category, KeyChord Key, KeyChord Default, bool Enabled)> rows,
        KeyChord menuKey, string kiln, string menuName, IEnumerable<EmfKeyRow>? emf = null) =>
        Build(rows.Select(r => (r.Id, r.Description, r.Category, KeySlots.Of(r.Key), r.Default, r.Enabled)), menuKey, kiln, menuName, emf);

    /// <summary>Build the groups from plain rows with both columns' keys.</summary>
    public static IReadOnlyList<KeyGroup> Build(IEnumerable<(string Id, string Description, string Category, KeySlots Keys, KeyChord Default, bool Enabled)> rows,
        KeyChord menuKey, string kiln, string menuName, IEnumerable<EmfKeyRow>? emf = null) =>
        BuildCore(rows.Select(r => (r.Id, r.Description, r.Category, r.Keys, r.Default, r.Enabled, (string?)null, ((string?)null, (string?)null), 0L, (KeyScope?)null, false, false, (string?)null, (KeyAssignment[])[])),
            menuKey, kiln, menuName, emf);

    private static IReadOnlyList<KeyGroup> BuildCore(
        IEnumerable<(string Id, string Description, string Category, KeySlots Keys, KeyChord Default, bool Enabled, string? Window, (string? Help, string? Label) Texts, long Token, KeyScope? Scope, bool ClickModifier, bool AnyModifiers, string? OwnerId, KeyAssignment[] Seconds)> rows,
        KeyChord menuKey, string kiln, string menuName, IEnumerable<EmfKeyRow>? emf = null)
    {
        var groups = new List<(string Name, List<KeyAction> Actions)>();
        var menu = new KeyAction(KeyBindings.MenuId, menuName, kiln, menuKey, KeyBindings.MenuDefault, true, true);
        groups.Add((kiln, [menu]));
        foreach (var r in rows)
        {
            var group = string.IsNullOrWhiteSpace(r.Category) ? kiln : r.Category.Trim();
            var at = groups.FindIndex(g => string.Equals(g.Name, group, StringComparison.CurrentCultureIgnoreCase));
            if (at < 0)
            {
                groups.Add((group, []));
                at = groups.Count - 1;
            }
            var hudMouse = r.Id == HudMouseKey.Id;
            var name = hudMouse ? HudMouseKey.Title : NameOf(r.Id, r.Description);
            groups[at].Actions.Add(new KeyAction(r.Id, name, groups[at].Name, r.Keys.Keyboard, r.Default, false, r.Enabled, r.Window)
            {
                Pad = r.Keys.Pad,
                OneKey = KeyBindings.OneKey(r.Id),
                Help = r.Texts.Help,
                ContextLabel = hudMouse ? HudMouseKey.Subtitle : r.Texts.Label,
                BindingToken = r.Token,
                OwnerId = r.OwnerId,
                Scope = r.Scope,
                ClickModifier = r.ClickModifier,
                AnyModifiers = r.AnyModifiers,
                KeyboardSlots = r.Keys.Items.Where(x => !x.IsController).ToArray(),
                ControllerSlots = r.Keys.Items.Where(x => x.IsController).ToArray(),
                Seconds = r.Seconds,
            });
        }
        // A mod can register any binding id, including an EMF row's preferred one. Give each cell a distinct identity.
        var ids = groups.SelectMany(g => g.Actions).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var r in emf ?? [])
        {
            var group = string.IsNullOrWhiteSpace(r.ModName) ? r.ModId : r.ModName.Trim();
            var at = groups.FindIndex(g => string.Equals(g.Name, group, StringComparison.CurrentCultureIgnoreCase));
            if (at < 0)
            {
                groups.Add((group, []));
                at = groups.Count - 1;
            }
            var id = r.Id;
            while (!ids.Add(id)) id = "@" + id;
            groups[at].Actions.Add(new KeyAction(id, NameOf(r.Id, r.Label), groups[at].Name, r.Chord ?? KeyChord.None, r.DefaultChord ?? KeyChord.None,
                false, true, Emf: r) { OwnerId = r.ModId });
        }
        var first = groups[0];
        var rest = groups.Skip(1).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase);
        return [new KeyGroup(first.Name, first.Actions), .. rest.Select(g => new KeyGroup(g.Name, g.Actions))];
    }

    /// <summary>The preferred id of the row of ShroudForge's own window.</summary>
    internal const string WindowId = "shroudforge.window";

    /// <summary>The groups with a row for the key ShroudForge's own window opens with (<paramref name="key"/>, ShroudForge's
    /// form: "SDL:66"), in ShroudForge's group; the same groups for no key, or for one no Kiln binding can share (the left or
    /// right mouse button, a chord with the Windows key).</summary>
    internal static IReadOnlyList<KeyGroup> WithWindow(IReadOnlyList<KeyGroup> groups, string? key)
    {
        if (string.IsNullOrEmpty(key) || SfShortcuts.ToChords(key) is not { Count: > 0 } chords) return groups;
        const string owner = "ShroudForge";
        var id = WindowId;
        while (groups.Any(g => g.Actions.Any(a => a.Id == id))) id = "@" + id;  // a mod may register any id
        var row = new KeyAction(id, KilnText.T("keyspage.window.name"), owner, chords[0], chords[0], false, true)
        {
            External = true,
            KeyboardSlots = chords.Select((k, i) => new KeyAssignment(i == 0 ? "keyboard" : "keyboard." + i, k, k, false)).ToArray(),
        };
        var list = groups.ToList();
        var at = list.FindIndex(g => string.Equals(g.Name, owner, StringComparison.CurrentCultureIgnoreCase));
        if (at >= 0) list[at] = new KeyGroup(list[at].Name, [row with { Group = list[at].Name }, .. list[at].Actions]);
        else
        {
            // by name behind Kiln's group, as BuildCore orders them
            at = list.FindIndex(Math.Min(1, list.Count), g => StringComparer.CurrentCultureIgnoreCase.Compare(g.Name, owner) > 0);
            list.Insert(at < 0 ? list.Count : at, new KeyGroup(owner, [row]));
        }
        return list;
    }

    /// <summary>The groups whose owner's name (the mod's name, or Kiln) contains <paramref name="term"/>, any case, each with all its
    /// actions and in the page's order, and of the other groups the actions whose name or context label, as the page shows them,
    /// contains it (<see cref="KeyAction.Name"/>, <see cref="KeyAction.ContextLabel"/>); every group, the same list, for an empty
    /// or blank term. The match is not on the actions' ids.</summary>
    public static IReadOnlyList<KeyGroup> Filter(IReadOnlyList<KeyGroup> groups, string? term)
    {
        var t = term?.Trim();
        if (string.IsNullOrEmpty(t)) return groups;
        var found = new List<KeyGroup>();
        foreach (var g in groups)
        {
            if (g.Name.Contains(t, StringComparison.OrdinalIgnoreCase)) found.Add(g);
            else if (g.Actions.Where(a => a.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                         a.ContextLabel?.Contains(t, StringComparison.OrdinalIgnoreCase) == true).ToArray() is { Length: > 0 } rows)
                found.Add(new KeyGroup(g.Name, rows));
        }
        return found;
    }

    /// <summary>The groups the search leaves (<see cref="Filter(IReadOnlyList{KeyGroup}, string)"/>), each with the rows the
    /// page's filters leave: with <paramref name="conflictsOnly"/> the actions that share a key (<paramref name="clashes"/>:
    /// the whole page's, so a clash with a mod the search hides counts), with <paramref name="changedOnly"/> those with a key
    /// that is not its default (<see cref="KeyAction.AnyDiffers"/>), with both those that are both. A group without a row
    /// goes.</summary>
    public static IReadOnlyList<KeyGroup> Filter(IReadOnlyList<KeyGroup> groups, string? term, bool conflictsOnly, bool changedOnly,
        IReadOnlyDictionary<KeyChord, IReadOnlyList<KeyAction>> clashes)
    {
        var found = Filter(groups, term);
        if (!conflictsOnly && !changedOnly) return found;
        var left = new List<KeyGroup>();
        foreach (var g in found)
        {
            var rows = g.Actions.Where(a => (!changedOnly || a.AnyDiffers) && (!conflictsOnly || SharedWith(a, clashes).Count > 0)).ToArray();
            if (rows.Length > 0) left.Add(new KeyGroup(g.Name, rows));
        }
        return left;
    }

    /// <summary>Where the focus goes when the row <paramref name="id"/> left the list (its key is the default again under
    /// "Non-default only"): the next row of the list as it was (<paramref name="before"/>) that is still <paramref
    /// name="shown"/>, else the nearest one over it; null when no row is left.</summary>
    public static string? NextShown(IReadOnlyList<KeyGroup> before, IReadOnlyList<KeyGroup> shown, string id)
    {
        var there = shown.SelectMany(g => g.Actions).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var ids = before.SelectMany(g => g.Actions).Select(a => a.Id).ToArray();
        var at = Array.IndexOf(ids, id);
        for (var i = at + 1; i < ids.Length; i++)
            if (there.Contains(ids[i])) return ids[i];
        for (var i = at - 1; i >= 0; i--)
            if (there.Contains(ids[i])) return ids[i];
        return null;
    }

    /// <summary>The key columns' widths in UI units (plate 03: 146 and 135, never narrower), grown to the widest key cap
    /// (<paramref name="widestKey"/>, its cap's width) and the widest controller combination in words (<paramref
    /// name="widestPad"/>) plus their cells' padding, so a long chord is not cut; together never more than half the row
    /// (<paramref name="row"/>), so the action's name keeps the rest. Nothing a player drags.</summary>
    public static (float Keyboard, float Controller) Columns(float widestKey, float widestPad, float row)
    {
        var key = Math.Max(146f, widestKey + 24);
        var pad = Math.Max(135f, widestPad + 24);
        var most = Math.Max(281f, row * 0.5f);  // the plate's two columns fit at any size
        if (key + pad > most)
        {
            // share what there is in proportion, neither under the plate's width
            var over = key + pad - most;
            var growK = key - 146;
            var growP = pad - 135;
            var grow = growK + growP;
            if (grow > 0)
            {
                key -= over * growK / grow;
                pad -= over * growP / grow;
            }
        }
        return (Math.Max(146f, key), Math.Max(135f, pad));
    }

    /// <summary>What an action is called: its description, or its id in words when it has none (a binding registered without
    /// one gets its id as its description).</summary>
    public static string NameOf(string id, string? description) =>
        string.IsNullOrWhiteSpace(description) || description == id ? TextFit.Humanize(id) : description.Trim();

    // Kiln stores punctuation by physical position, EMF by virtual key. Compare the keys a press produces on this layout.
    internal static KeyChord ClashKey(KeyAction a, KeyChord key)
    {
        if (a.Emf is null && KeyNames.Oem(key.VirtualKey) && KeyLayout.Map is { } map)
            foreach (var (scan, place) in KeyNames.Places)
                if (place == key.VirtualKey)
                {
                    var vk = map(scan, KeyLayout.VscToVkEx);
                    if (KeyNames.Oem(vk)) return key with { VirtualKey = vk };
                    break;
                }
        return key;
    }

    private static readonly KeyDevice[] Devices = [KeyDevice.Keyboard, KeyDevice.Controller];

    /// <summary>The actions that share a key with another enabled action, by key (None never clashes): a keyboard key with
    /// the actions on it in the Keyboard column, a controller button with those in the Controller column.</summary>
    public static IReadOnlyDictionary<KeyChord, IReadOnlyList<KeyAction>> Clashes(IEnumerable<KeyGroup> groups)
    {
        // Compare assignments sharing a possible trigger. Generic Ctrl can match both sides,
        // but LeftCtrl and RightCtrl cannot fire on the same press. The same pairwise rule
        // applies to two exclusive actions that both overlap a global one.
        var by = new Dictionary<uint, List<(KeyAction Action, KeyChord Key)>>();
        foreach (var a in groups.SelectMany(g => g.Actions))
        {
            if (!a.Enabled || a.Emf is { Shared: true }) continue;
            foreach (var d in Devices)
                for (var i = 0; i < a.Count(d); ++i)
                {
                    if (a.On(d, i) is not { IsNone: false } k) continue;
                    var key = ClashKey(a, k);
                    var trigger = KeyNames.ModOf(key.VirtualKey) switch
                    {
                        KeyMods.Shift => 0x10u, KeyMods.Ctrl => 0x11u, KeyMods.Alt => 0x12u, _ => key.VirtualKey,
                    };
                    if (!by.TryGetValue(trigger, out var list)) by[trigger] = list = [];
                    list.Add((a, key));
                }
        }
        var result = new Dictionary<KeyChord, Dictionary<string, KeyAction>>();
        foreach (var list in by.Values)
            foreach (var (a, key) in list)
                foreach (var (b, other) in list)
                {
                    if (!Overlap(a, b) || !SamePress(key, a.AnyModifiers, other, b.AnyModifiers)) continue;
                    if (!result.TryGetValue(key, out var members)) result[key] = members = new(StringComparer.Ordinal);
                    members.TryAdd(a.Id, a);
                    members.TryAdd(b.Id, b);
                }
        return result.ToDictionary(p => p.Key, p => (IReadOnlyList<KeyAction>)p.Value.Values.ToArray());
    }

    private static bool SamePress(KeyChord a, bool anyA, KeyChord b, bool anyB)
    {
        if (a == b) return true;
        if (a.IsNone || b.IsNone || a.IsPad || b.IsPad) return false;
        if (!KeyNames.MatchesKey(a.VirtualKey, b.VirtualKey, 0) && !KeyNames.MatchesKey(b.VirtualKey, a.VirtualKey, 0)) return false;
        var held = a.Mods | b.Mods;
        return KeyNames.ModsFit(a.Mods, held, a.VirtualKey, anyA) && KeyNames.ModsFit(b.Mods, held, b.VirtualKey, anyB);
    }

    private static bool Overlap(KeyAction a, KeyAction b) => a.Id != b.Id && a.Scope?.Excludes(b.Scope) != true;

    /// <summary>Other actions on a slot, or on any slot of the column.</summary>
    public static IReadOnlyList<KeyAction> SharedOn(KeyAction a, KeyDevice d,
        IReadOnlyDictionary<KeyChord, IReadOnlyList<KeyAction>> clashes, int? index = null)
    {
        if (!a.Enabled || a.Emf is { Shared: true }) return [];
        var shared = new List<KeyAction>();
        var end = index.HasValue ? index.Value + 1 : a.Count(d);
        for (var i = index ?? 0; i < end; ++i)
        {
            var chord = ClashKey(a, a.On(d, i));
            if (chord.IsNone || !clashes.TryGetValue(chord, out var list)) continue;
            foreach (var x in list)
                if (Overlap(a, x) && MatchingKey(x, chord, a.AnyModifiers) is not null && !shared.Contains(x)) shared.Add(x);
        }
        return shared;
    }

    /// <summary>Who uses <paramref name="chord"/> already, if <paramref name="a"/> took it: the other actions a press of it
    /// would fire too, each with its own key.</summary>
    public static List<(KeyAction Action, KeyChord Key)> UsedBy(IReadOnlyList<KeyGroup> groups, KeyAction a, KeyChord chord)
    {
        // the action with that key alone, beside everyone else's keys
        var taken = a with
        {
            Key = chord.IsPad ? KeyChord.None : chord, Pad = chord.IsPad ? chord : KeyChord.None, KeyboardSlots = [], ControllerSlots = [],
        };
        var all = groups.Select(g => new KeyGroup(g.Name, g.Actions.Select(x => x.Id == a.Id ? taken : x).ToArray()));
        var clash = ClashKey(taken, chord);
        return SharedOn(taken, chord.IsPad ? KeyDevice.Controller : KeyDevice.Keyboard, Clashes(all))
            .Select(x => (x, KeyOf(x, clash, taken.AnyModifiers))).ToList();
    }

    public static IReadOnlyList<KeyAction> SharedWith(KeyAction a, IReadOnlyDictionary<KeyChord, IReadOnlyList<KeyAction>> clashes) =>
        SharedOn(a, KeyDevice.Keyboard, clashes).Union(SharedOn(a, KeyDevice.Controller, clashes)).ToArray();

    private static KeyChord? MatchingKey(KeyAction a, KeyChord clash, bool any)
    {
        var d = clash.IsPad ? KeyDevice.Controller : KeyDevice.Keyboard;
        KeyChord? alias = null;
        for (var i = 0; i < a.Count(d); ++i)
        {
            var key = a.On(d, i);
            var actual = ClashKey(a, key);
            if (actual == clash) return key;
            if (SamePress(actual, a.AnyModifiers, clash, any)) alias ??= key;
        }
        return alias;
    }

    public static KeyChord KeyOf(KeyAction a, KeyChord clash, bool any = false) =>
        MatchingKey(a, clash, any) ?? a.On(clash.IsPad ? KeyDevice.Controller : KeyDevice.Keyboard);

    /// <summary>What a clashing row's second line says ("Shared with &lt;mod&gt;: &lt;action&gt;", or with "(+N more)" when
    /// several other actions share the key); empty when the action does not clash.</summary>
    public static string SharedLine(IReadOnlyList<KeyAction> shared)
    {
        if (shared.Count == 0) return "";
        var first = shared[0];
        return shared.Count == 1
            ? KilnText.T("keyspage.shared_with", ("owner", first.Group), ("action", Named(first)))
            : KilnText.Plural("keyspage.shared_more", shared.Count - 1, ("owner", first.Group), ("action", Named(first)));
    }

    /// <summary>An action's name with when it works after it ("Copy coordinates (World map)"), where both are one text; the name
    /// alone without a context label.</summary>
    public static string Named(KeyAction a) => Named(a.Name, a.ContextLabel);

    internal static string Named(string name, string? context) =>
        context is null ? name : KilnText.T("keyspage.action_context", ("action", name), ("context", context));

    /// <summary>A row's second line: where the key of another program's row is changed, and who shares the key.</summary>
    public static string SecondLine(KeyAction a, IReadOnlyList<KeyAction> shared)
    {
        var line = SharedLine(shared);
        if (!a.External) return line;
        var note = KilnText.T("keyspage.window.note");
        return line.Length == 0 ? note : note + " · " + line;
    }

    /// <summary>The controller button a pad chord shows as a glyph ("Pad:Y" -> Y), or null for a chord drawn as words (a
    /// combination, a stick, the d-pad).</summary>
    public static UiHintAction? Glyph(KeyChord k)
    {
        if (!k.IsPad || (k.Mods & PadKeys.Mods) != 0) return null;
        return k.VirtualKey switch
        {
            PadKeys.A => UiHintAction.Confirm,
            PadKeys.B => UiHintAction.Back,
            0x20E => UiHintAction.Alt,     // X
            0x20F => UiHintAction.Search,  // Y
            PadKeys.LB => UiHintAction.Previous,
            PadKeys.RB => UiHintAction.Next,
            PadKeys.LT => UiHintAction.LeftTrigger,
            PadKeys.RT => UiHintAction.RightTrigger,
            _ => null,
        };
    }

    /// <summary>A pad chord in words ("Pad:LB+A" -> "LB + A"; "Pad:Up" -> "D-pad up").</summary>
    public static string PadWords(KeyChord k)
    {
        if (!k.IsPad) return "";
        var name = PadKeys.Name(k.VirtualKey, k.Mods)[PadKeys.Prefix.Length..];
        return string.Join(" + ", name.Split('+').Select(p => p switch
        {
            "Up" => KilnText.T("keyspage.pad.up"),
            "Down" => KilnText.T("keyspage.pad.down"),
            "Left" => KilnText.T("keyspage.pad.left"),
            "Right" => KilnText.T("keyspage.pad.right"),
            "LS" => KilnText.T("keyspage.pad.ls"),
            "RS" => KilnText.T("keyspage.pad.rs"),
            "Start" => KilnText.T("keyspage.pad.start"),
            "Back" => KilnText.T("keyspage.pad.back"),
            _ => p,
        }));
    }
}

/// <summary>A button at the foot of the Keys page's side panel (<see cref="KeysModel.InfoButtons"/>).</summary>
internal enum KeysButton
{
    /// <summary>Stop listening.</summary>
    Cancel,
    /// <summary>Unbind the column's key (the listening column's, or the selected cell's); both for a one-key action.</summary>
    Unbind,
    /// <summary>"Add a second key" or "Add a second button" to the selected column, or to the listening one.</summary>
    AddKey,
    /// <summary>"Change F9 to K?": the old key stays.</summary>
    KeepKey,
    /// <summary>"Change F9 to K?": the captured key is taken.</summary>
    ConfirmKey,
    /// <summary>"Put every key of the owner back?": keep them.</summary>
    Keep,
    /// <summary>"Put every key of the owner back?": reset them.</summary>
    ResetGroup,
    /// <summary>The action's keys back to their defaults (both columns).</summary>
    Reset,
    /// <summary>Ask to reset every key of the action's owner.</summary>
    ResetOwner,
    /// <summary>Show or hide the raw ID.</summary>
    Raw,
    /// <summary>Use the shared HUD key by holding it or pressing it once.</summary>
    HudMouseMode,
}

internal static partial class KeysModel
{
    /// <summary>The side panel's buttons, top to bottom (the controller's focus goes down them in this order): while a column
    /// listens (<paramref name="listening"/>) Cancel and its Unbind; while a captured key is asked about
    /// (<paramref name="asked"/>) Cancel and Confirm; while the owner's reset is asked
    /// (<paramref name="confirming"/>) Keep and Reset; else, for the selected action and the column of its cell
    /// (<paramref name="column"/>), Reset when a key differs from its default (never on a second key's cell), Unbind when that
    /// column has a key (any column of a one-key action), "Add a second key" when the column has a free second slot, the owner's reset when
    /// <paramref name="ownerCanReset"/>, and the raw ID. While a column listens and has a free second slot, "Add a second key"
    /// is offered too, over Cancel: a click on a cell listens at once, and a mouse would else need "Cancel rebind" first. A
    /// second key's cell that listens before it has a key offers Cancel only (nothing there to unbind).</summary>
    public static IReadOnlyList<KeysButton> InfoButtons(KeyAction? selected, KeyDevice column, KeyAction? listening, bool confirming,
        bool ownerCanReset, int? index = null, bool asked = false)
    {
        if (listening is not null)
        {
            if (listening.Menu || listening.Emf is not null || (index >= listening.Count(column) && listening.FreeSecond(column) is not null))
                return [KeysButton.Cancel];
            // over Cancel, not under Unbind: the buttons stand from the panel's foot up, so Cancel and Unbind stay where they were
            return listening.Accepts(column) && listening.FreeSecond(column) is not null
                ? [KeysButton.AddKey, KeysButton.Cancel, KeysButton.Unbind]
                : [KeysButton.Cancel, KeysButton.Unbind];
        }
        if (asked) return [KeysButton.KeepKey, KeysButton.ConfirmKey];
        if (confirming) return [KeysButton.Keep, KeysButton.ResetGroup];
        if (selected is not { } a) return [];
        if (a.External) return [KeysButton.Raw];
        var list = new List<KeysButton>(5);
        if (a.Id == HudMouseKey.Id) list.Add(KeysButton.HudMouseMode);
        // none on a second key's cell: its default is no key, and Unbind ("Remove this key") is that reset
        var changed = !a.OneKey && index is { } i && a.Slot(column, i) is { } slot ? slot.IsOverridden && !slot.Second : a.Changed;
        if (changed && a.Emf?.Locked is null) list.Add(KeysButton.Reset);
        var bound = a.OneKey ? !a.Key.IsNone || !a.Pad.IsNone : !a.On(column, index ?? 0).IsNone;
        if (!a.Menu && a.Emf is null && bound) list.Add(KeysButton.Unbind);
        if (a.Accepts(column) && a.FreeSecond(column) is not null) list.Add(KeysButton.AddKey);
        if (ownerCanReset) list.Add(KeysButton.ResetOwner);
        list.Add(KeysButton.Raw);
        return list;
    }

    /// <summary>How a controller combination is pressed, for the side panel ("On a controller, hold RT, then press RB."): its
    /// held buttons first, then its last one (Pad:RT+RB fires when RB is pressed with RT held, not RT with RB held); null for
    /// one button or none.</summary>
    public static string? PadHowTo(KeyChord pad)
    {
        if (!pad.IsPad || (pad.Mods & PadKeys.Mods) == KeyMods.None) return null;
        // The HUD key's default. Inserting two button labels like "Left stick press" in a sentence
        // repeats the verb in several languages and can crowd the other action out of the clash list.
        if (pad is { VirtualKey: PadKeys.RS, Mods: KeyMods.PadLS }) return KilnText.T("hudmouse.sticks");
        var held = new List<string>(3);
        foreach (var vk in (ReadOnlySpan<uint>)[PadKeys.LB, PadKeys.RB, PadKeys.LT, PadKeys.RT, PadKeys.LS, PadKeys.RS])
            if ((pad.Mods & PadKeys.ModOf(vk)) != 0) held.Add(PadWords(new KeyChord(vk, KeyMods.None)));
        return KilnText.T("keyspage.info.pad_combo", ("held", string.Join(" + ", held)),
            ("button", PadWords(new KeyChord(pad.VirtualKey, KeyMods.None))));
    }

    /// <summary>The left stick's tilt as a direction of the page's navigation: 1 right, -1 left, 0 none (within half of full
    /// tilt, or nearer up or down).</summary>
    public static int StickTilt(System.Numerics.Vector2 stick) =>
        Math.Abs(stick.X) < 0.5f || Math.Abs(stick.X) <= Math.Abs(stick.Y) ? 0 : stick.X > 0 ? 1 : -1;

    /// <summary>A controller's Right on <paramref name="cell"/> of <paramref name="a"/> goes to the side panel's buttons: the
    /// row's rightmost cell that takes the focus (the Controller column's, or the Keyboard column's when the action has no
    /// controller button to set: the menu's key, a window key, an EMF mod's key). ImGui's own navigation moves right only to
    /// an item level with the cell, and the buttons sit at the panel's foot.</summary>
    public static bool RightGoesToPanel(KeyAction a, KeyDevice cell, int index = 0) =>
        cell == KeyDevice.Controller || !a.Accepts(KeyDevice.Controller) || index >= a.Count(KeyDevice.Controller);
}

/// <summary>What a press did to the Keys page's capture (window thread).</summary>
internal enum CaptureStep
{
    /// <summary>Taken while waiting (a modifier, a held shoulder button, a repeat): keep waiting.</summary>
    Wait,
    /// <summary>The other device's press: refused, keep waiting.</summary>
    Refused,
    /// <summary>A wheel notch in the Controller column: the page scrolls, keep waiting.</summary>
    Pass,
    /// <summary>Escape or the controller's B: the capture ends, nothing changes.</summary>
    Cancel,
    /// <summary>The new key: the capture ends.</summary>
    Bind,
}

/// <summary>The Keys page's "press a key" (one at a time). Armed and cancelled on the render thread; presses arrive on the
/// window thread (UiEngine's capture box). Pure apart from the clock.</summary>
internal sealed class KeyCapture
{
    private readonly object _lock = new();
    private string? _id;
    private KeyDevice _device;
    private bool _single;    // an EMF mod's key: one plain keyboard key
    private bool _modifierOnly;
    private int _controller = -1;
    internal int Index { get; private set; }
    private uint _held;      // LB, RB, LT, RT, LS or RS went down in the Controller column: held for a combination, or alone on release
    private KeyMods _heldMods;  // the other ones held when it went down (kiln.ui's pad modifiers): kept if all go up at once
    private long _heldAt;    // when (Clock) it went down
    private PadButtons _seenTogether;  // legacy frame snapshots that actually contained the held button
    private string? _refusal;
    private long _refusedAt = long.MinValue;
    private bool _bound;  // ended with a key: the question about it may be up (Waiting)
    private IReadOnlyList<KeyChord>? _others;  // the action's keys in the column's other cells: a press of one is refused

    /// <summary>How long a shoulder button the render thread never saw held waits before it counts as let go (a tap shorter
    /// than a frame): the press comes from the game's controller poll, the render thread's view of the buttons is latched
    /// once a frame, so a press can be newer than the view the page reads.</summary>
    internal const int UnseenReleaseMs = 250;

    /// <summary>How long after a refused press the page ignores an activation of the listening cell (the refused Enter, Space
    /// or A reaches ImGui's navigation too).</summary>
    internal const int RefusedMs = 300;

    /// <summary>Milliseconds, monotonic (the tests set it).</summary>
    internal Func<long> Clock { get; init; } = static () => Environment.TickCount64;

    /// <summary>The binding waiting for its key, or null.</summary>
    public string? Id
    {
        get { lock (_lock) return _id; }
    }

    /// <summary>The column it listens on.</summary>
    public KeyDevice Device
    {
        get { lock (_lock) return _device; }
    }

    /// <summary>Why the last press was refused (a Kiln text key), or null.</summary>
    public string? Refusal
    {
        get { lock (_lock) return _refusal; }
    }

    /// <summary>A modifier awaiting its release or the next key.</summary>
    public uint Held
    {
        get { lock (_lock) return _held; }
    }

    public bool Armed => Id is not null;

    /// <summary>Listening, or ended with a key whose question the page has not yet answered or dropped
    /// (<see cref="Settle"/>).</summary>
    public bool Waiting
    {
        get { lock (_lock) return _id is not null || _bound; }
    }

    /// <summary>The question about the captured key was answered or dropped.</summary>
    public void Settle()
    {
        lock (_lock) _bound = false;
    }

    /// <summary>A press was refused within the last <see cref="RefusedMs"/>.</summary>
    public bool RefusedJustNow
    {
        get
        {
            long at;
            lock (_lock) at = _refusedAt;
            return at != long.MinValue && Clock() - at < RefusedMs;
        }
    }

    /// <summary>Waits for a key for <paramref name="id"/>. <paramref name="single"/>: it takes one plain keyboard key an EMF
    /// setting can hold (no modifiers, no mouse button, no controller button).</summary>
    public void Arm(string id, KeyDevice device, bool single = false, bool modifierOnly = false, int index = 0,
        IReadOnlyList<KeyChord>? others = null)
    {
        lock (_lock)
        {
            _id = id;
            _device = device;
            Index = index;
            _modifierOnly = modifierOnly;
            _controller = -1;
            _single = single && device == KeyDevice.Keyboard;
            _bound = false;
            _others = others;
            _held = 0;
            _heldMods = KeyMods.None;
            _refusal = null;
            _refusedAt = long.MinValue;
        }
    }

    public void Cancel()
    {
        lock (_lock)
        {
            _id = null;
            _bound = false;
            _held = 0;
            _heldMods = KeyMods.None;
            _refusal = null;
            _refusedAt = long.MinValue;
        }
    }

    /// <summary>A press or release while armed. Auto-repeat is suppressed by UiEngine. <paramref name="chord"/> is the new key on <see cref="CaptureStep.Bind"/>.</summary>
    public CaptureStep Take(uint vk, uint scan, KeyMods mods, out KeyChord chord, bool down = true, int controller = -1, bool disconnected = false, bool classic = false)
    {
        chord = KeyChord.None;
        lock (_lock)
        {
            if (_id is null) return CaptureStep.Pass;
            var pad = PadKeys.IsPad(vk);
            // The classic tab has a single button for both devices. Its plain B is bindable.
            var device = classic && !_modifierOnly ? (pad ? KeyDevice.Controller : KeyDevice.Keyboard) : _device;
            if (pad && _held != 0 && device == KeyDevice.Controller && controller != _controller) return CaptureStep.Pass;
            if (!down)
            {
                if (_held == 0 || _held != KeyNames.Sided(vk, scan)) return CaptureStep.Pass;
                if (disconnected) return End(CaptureStep.Cancel);
                if (_modifierOnly)
                {
                    chord = new KeyChord(KeyNames.ModOf(vk) switch
                    {
                        KeyMods.Shift => 0x10, KeyMods.Ctrl => 0x11, _ => 0x12,
                    }, KeyMods.None);
                }
                // Release events carry the new poll's mask, which may include a newly pressed
                // modifier. Only the buttons held at the original press belong to this chord.
                else chord = new KeyChord(vk, _heldMods);
                return Bind(chord);
            }
            if (!pad && vk == 0x1B) return End(CaptureStep.Cancel);  // Escape
            if (_id == HudMouseKey.Id && MouseKeys.IsWheel(vk)) return CaptureStep.Pass;
            if (!classic && pad && vk == PadKeys.B && (mods & PadKeys.Mods) == 0 && _held == 0) return End(CaptureStep.Cancel);  // B alone: Back
            if (_modifierOnly)
            {
                if (pad && vk == PadKeys.B && mods == 0) return End(CaptureStep.Cancel);
                if (KeyNames.ModOf(vk) == KeyMods.None || _held != 0 || (mods & ~KeyNames.ModOf(vk)) != 0)
                {
                    _held = 0;
                    return Refuse("keyspage.refused.modifier");
                }
                _held = KeyNames.Sided(vk, scan);
                _refusal = null;
                return CaptureStep.Wait;
            }
            if (!_single && !pad && KeyNames.ModOf(vk) != KeyMods.None) return CaptureStep.Wait;
            if (_single)
            {
                // an EMF setting is read with GetAsyncKeyState: a key by its code, as the layout sends it (no place for a
                // punctuation key), alone; the wheel scrolls the page
                if (MouseKeys.IsWheel(vk)) return CaptureStep.Pass;
                if (pad || MouseKeys.IsButton(vk)) return Refuse("keyspage.refused.emf_input");
                if ((mods & (KeyMods.Ctrl | KeyMods.Shift | KeyMods.Alt)) != 0) return Refuse("keyspage.refused.emf_chord");
                if (EmfKeys.NameOf(vk) is null) return Refuse("keyspage.refused.emf_key");
                chord = new KeyChord(vk, KeyMods.None);
                return Bind(chord);
            }
            if (device == KeyDevice.Keyboard)
            {
                if (pad) return Refuse("keyspage.refused.want_keyboard");
                if (!classic && _id == ChatLogKey.Id && (MouseKeys.IsWheel(vk) || MouseKeys.IsButton(vk)))
                    return Refuse("keyspage.refused.chat_log_mouse");  // the chat field gets no mouse buttons
                // a key, or the middle or a side button, or a notch of the wheel; a punctuation key by its place
                chord = new KeyChord(KeyNames.PressCode(vk, scan), mods & (KeyMods.Ctrl | KeyMods.Shift | KeyMods.Alt));
                return Bind(chord);
            }
            // the Controller column (the Keys tab's rules): LB, RB, LT, RT, LS or RS going down is held for a combination (the newest
            // one is let go alone to bind it), any other button binds with the held ones
            if (!pad) return MouseKeys.IsWheel(vk) ? CaptureStep.Pass : Refuse("keyspage.refused.want_pad");
            // Older producers report the stick press but omit its modifier bit on the next
            // button. They also lack controller indices, so guessing could join two pads.
            if (controller < 0 && _held is PadKeys.LS or PadKeys.RS && (mods & PadKeys.ModOf(_held)) == 0)
                return End(CaptureStep.Cancel);
            if (PadKeys.ModOf(vk) != KeyMods.None)
            {
                _held = vk;
                _controller = controller;
                _heldMods = mods & PadKeys.Mods & ~PadKeys.ModOf(vk);
                _heldAt = Clock();
                _seenTogether = PadButtons.None;
                return CaptureStep.Wait;
            }
            chord = new KeyChord(vk, mods & PadKeys.Mods);
            return Bind(chord);
        }
    }

    /// <summary>Fallback for pad events without a controller index. The controller modifier
    /// held last, let go with no other button pressed meanwhile, binds that button with the ones held when it went down and
    /// any still held that the page saw together with it. A button this view
    /// has not shown held yet is not let go (the view can be older than the press) until <see cref="UnseenReleaseMs"/>
    /// passed.</summary>
    public bool Released(PadButtons heldNow, out KeyChord chord)
    {
        chord = KeyChord.None;
        lock (_lock)
        {
            // Modern callbacks include the pad index and its own release. Never combine pads
            // through a frame snapshot. Only legacy producers need the polling fallback.
            if (_id is null || _held == 0 || _modifierOnly || _controller >= 0) return false;
            if ((heldNow & ButtonOf(_held)) != 0)
            {
                _seenTogether |= heldNow;
                return false;
            }
            if (_seenTogether == PadButtons.None && Clock() - _heldAt < UnseenReleaseMs) return false;
            // A button first seen after the release cannot be part of the captured combination.
            heldNow &= _seenTogether;
            var mods = _heldMods;
            if ((heldNow & PadButtons.LeftStick) != 0) mods |= KeyMods.PadLS;
            if ((heldNow & PadButtons.RightStick) != 0) mods |= KeyMods.PadRS;
            if ((heldNow & PadButtons.LB) != 0) mods |= KeyMods.PadLB;
            if ((heldNow & PadButtons.RB) != 0) mods |= KeyMods.PadRB;
            if ((heldNow & PadButtons.LT) != 0) mods |= KeyMods.PadLT;
            if ((heldNow & PadButtons.RT) != 0) mods |= KeyMods.PadRT;
            chord = new KeyChord(_held, mods & ~PadKeys.ModOf(_held));
            return Bind(chord) == CaptureStep.Bind;
        }
    }

    internal static PadButtons ButtonOf(uint vk) => vk switch
    {
        PadKeys.LS => PadButtons.LeftStick,
        PadKeys.RS => PadButtons.RightStick,
        PadKeys.LB => PadButtons.LB,
        PadKeys.RB => PadButtons.RB,
        PadKeys.LT => PadButtons.LT,
        PadKeys.RT => PadButtons.RT,
        _ => PadButtons.None,
    };

    private CaptureStep End(CaptureStep how)
    {
        _id = null;
        _bound = how == CaptureStep.Bind;
        _held = 0;
        _heldMods = KeyMods.None;
        _refusal = null;
        return how;
    }

    // The press gives a key: that ends the capture, unless the action has it in another of the column's cells already (a
    // second cell showing it would look like two keys).
    private CaptureStep Bind(KeyChord chord)
    {
        if (_others is { } others)
            foreach (var other in others)
                if (other == chord)
                {
                    _held = 0;  // a held button let go after this binds nothing on its own
                    _heldMods = KeyMods.None;
                    return Refuse(chord.IsPad ? "keyspage.refused.same_button" : "keyspage.refused.same_key");
                }
        return End(CaptureStep.Bind);
    }

    private CaptureStep Refuse(string why)
    {
        _refusal = why;
        _refusedAt = Clock();
        return CaptureStep.Refused;
    }
}
