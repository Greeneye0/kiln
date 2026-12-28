// SPDX-License-Identifier: MIT
// The Kiln shell's Keys page (lane C4, plate 03): every key binding grouped by its owner (Kiln first, with the menu's own
// key; the others in the sort selector's order, names A to Z at first: ModListSort), a Keyboard and a Controller column,
// the actions that share a key naming who they clash with and pulsing warm ember (listed in full in the inspector too),
// rebinding by press (the column says which device it listens for), reset per
// slot and per owner (asked first), unbind. A key that is not its default has a mark in its cell, and two check boxes leave
// only the clashing or only the changed actions. PageKeysModel handles capture and KeyBindings owns keybinds.json.
// Without kiln.ui.widgets the legacy Keys tab shows instead. Render thread only (the capture's
// presses arrive on the window thread through UiEngine's capture box). An EMF mod's key setting is a row of its own
// (EmfKeys.cs): one keyboard key, the Controller column says so, no unbind, and a change goes through the setting's channel as
// on the Settings page.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

namespace Kiln;

internal static partial class KilnShell
{
    static partial void KeysPage(ref IKilnPage? page) => page = new PageKeys();
}

/// <summary>The Keys page.</summary>
internal sealed class PageKeys : IKilnPage
{
    internal const string BoxId = "keys.page\n";  // UiEngine's capture box while a binding waits for its key

    // a binding's row, UI units (HadToRegister 12-01: "a lot of vertical space in each entry that causes more scrolling than
    // necessary"; was 76 units with 44-unit cells): as the Settings rows of 0.2.0-dev.32.3, a row is its 36-unit cells with a
    // 6-unit margin over and under them (48), a row with a second line ("Shared with <mod>: <action>") is 62; the rows grow
    // with the player's text scale (PageSettings.Grow), the cells keep their size
    internal const float RowUnits = PageSettings.FieldRow, SharedRowUnits = PageSettings.NoteRow, CellUnits = PageSettings.ControlRow;
    // a controller glyph in a cell (was 32 in the 44-unit cell)
    internal const float GlyphUnits = 28;
    // an owner's caption: 20 units over its line, 4 under it to its first row (was 26 and 12)
    internal const float CaptionOver = 20, CaptionUnder = 4;
    // the search over the list (the Commands page's: 30 units in, 47 tall, 108 down under a head that ends at 111) and the gap
    // under it; its focus key for the shell
    private const float SearchX = 30, SearchH = 47, SearchLift = 3, SearchGap = 8;
    // what of the search field is no room for its hint (kiln.ui's search: 14 in, the 15-unit magnifier, 12 to the text, which
    // starts 3 back and 3 on; 14 at its right end)
    private const float SearchHintChrome = 14 + 15 + 12 - 3 + 3 + 14;
    internal const string SearchFocus = "keys.search";
    // the filters' check boxes (kiln.ui's: a 24-unit box, 5 units around it, 9 to its label): beside the title, or on a line
    // of their own under the search (FilterPlaces); their focus keys
    private const float FilterChrome = 43, FilterH = 34, FilterGap = 14, FilterLineGap = 6;
    private const string ConflictsFocus = "keys.conflicts", ChangedFocus = "keys.changed";
    /// <summary>The mark of a key that is not its default: a round gold spot in its cell's corner, this wide in UI units (a
    /// clash is the ember cell and the diamond beside the name).</summary>
    internal const float MarkUnits = 9;
    private const float MarkInset = 5;

    /// <summary>A binding's row height in UI units: one line, or a second one under the name (a shared key), at the
    /// player's text scale <paramref name="grow"/>.</summary>
    internal static float RowHeightUnits(bool shared, float grow = 1) => (shared ? SharedRowUnits : RowUnits) * grow;

    private readonly SystemDraw _d = new();
    // the render thread replaces it (StartCapture); the window thread reads it to tell whether its press is for the current one
    internal KeyCapture Capture { get => _capture; private set => _capture = value; }
    private volatile KeyCapture _capture = new();
    private IReadOnlyList<KeyGroup> _groups = [];
    private IReadOnlyList<KeyGroup> _shown = [];  // the groups the search and the filters leave (all of them without either)
    private bool _conflictsOnly, _changedOnly;    // the filters (for the session)
    private bool _anyDiffers;                     // a key of the page is not its default (the foot explains the mark)
    private bool _onCell, _toFilter;              // a cell had the focus on the last frame; the ticked filter takes it on this one
    private readonly ModListSort _sort = new(ModsSort.NameAz);  // the groups' order (for the session)
    private IReadOnlyList<KeyGroup>? _sortedFrom;  // the shown groups _sorted was made of (null: make it again)
    private IReadOnlyList<KeyGroup> _sorted = [];  // the shown groups in the sort's order (the body draws these)
    private string _search = "";
    private bool _searchTyping, _toTop;           // the search box has the keyboard; the list starts at its top (a new search)
    private IReadOnlyDictionary<KeyChord, IReadOnlyList<KeyAction>> _clashes = new Dictionary<KeyChord, IReadOnlyList<KeyAction>>();
    private string? _selected;         // the action the inspector shows (follows the focus, or a click)
    private int _index;
    private KeyDevice _column;         // the column of its cell that had the focus or the click last (the inspector's Unbind)
    private string? _confirmGroup;     // "reset this owner's keys?" is asked
    private bool _raw;                 // the raw-ID view
    private bool _focusConfirm, _restoreCell;
    // A controller's way to the side panel's buttons (Steam Deck report, 0.2.0-dev.32.38: ImGui's navigation moves right only
    // to an item level with the cell, and the buttons sit at the panel's foot, so no row reached them): Right on a row's
    // rightmost cell focuses the first button (KeysModel.RightGoesToPanel), Left on a button goes back to the cell.
    private bool _toButtons;           // Right on a rightmost cell this frame: the first button takes the focus
    private bool _onButtons;           // a side-panel button has the focus (the hint bar's Confirm says Choose there)
    private int _stick, _stickWas;     // the left stick's new tilt this frame (1 right, -1 left: KeysModel.StickTilt), and last frame's
    private string? _captureCell;      // the cell that started the capture (focus goes back to it)

    // The side panel's clash rows are two controls each (HadToRegister, 1.0): the key cap changes that key there, through the
    // list's own capture, and the panel stays on the action it showed; the name takes the player to that action's cell.
    private sealed record RowCapture(string? Shown, KeyDevice Column, int Index, string Row, KeyDevice RowColumn, int RowSlot,
        string Cap);
    private RowCapture? _from;         // a capture a row's cap started: what the panel showed, with its cell, and the row's
    // the row changed last from the panel, listed on while the panel stays there: its new key may clash with someone else
    private (string? Shown, string Row, KeyDevice Column, int Slot)? _changed;
    private string? _held;             // the panel stays on it after a row's change, even where a filter took its row away
    private string? _pendingRow;       // the clash row's control that takes the focus when the panel draws it
    private bool _toRows;              // Right on a rightmost cell this frame: the first clash row takes the focus
    private bool _upToRows;            // Up from the first button: return to the last clash row
    private bool _subtitleFocused;     // let the player scroll freely once the HUD shortcut has come into view
    private bool _panelHasRows;        // the panel drew a clash row's control (so Right goes to the rows, not the buttons)
    private bool _onRowName, _onRowCap;  // a clash row's name or cap has the focus (the hint bar says what Confirm does)
    private string? _rowFocused;       // the row control that had the focus last frame: another one sounds
    private string? _rowsOf;           // the action the scrolled clash list was last drawn for: another starts at its top
    private int _builtCount = -1;
    private long _builtStamp;
    private string _builtLanguage = "";
    private (long Token, UiText? Help, UiText? Label)[] _builtBindings = [];
    private (long Token, UiText? Help, UiText? Label)[] _reading = [];  // this frame's one read of each binding (Refresh)
    // what each row draws every frame, made when the bindings change (no string building per frame): its controls' ids and
    // focus keys, its key's face in words, the actions it shares its key with
    private Dictionary<string, RowText> _text = new(StringComparer.Ordinal);
    private (long Stamp, float Scale, uint Revision) _columnsOf = (0, -1, 0);
    private (float Keyboard, float Controller) _columns;

    internal const double PulsePeriodMs = 1400.0;

    /// <summary>Smooth 0..1 pulse for clashing keys at frame time <paramref name="nowMs"/> (steady 0.75 when reduced motion
    /// is on).</summary>
    internal static float EmberPulse(double nowMs, bool reducedMotion)
    {
        if (reducedMotion || !double.IsFinite(nowMs)) return 0.75f;
        var phase = ((nowMs % PulsePeriodMs) + PulsePeriodMs) % PulsePeriodMs / PulsePeriodMs;
        return 0.5f - 0.5f * MathF.Cos((float)(2.0 * Math.PI * phase));
    }

    private static Color Mix(Color a, Color b, float k)
    {
        byte L(byte x, byte y) => (byte)Math.Clamp(MathF.Round(x + (y - x) * k), 0, 255);
        return new Color(L(a.R, b.R), L(a.G, b.G), L(a.B, b.B), L(a.A, b.A));
    }

    // ClashName and ClashCap: the ids of the two controls of this key's row in the side panel's clash list
    private sealed record CellText(string Hit, string Focus, string Face, IReadOnlyList<KeyAction> Shared, string ClashName,
        string ClashCap);

    private sealed class RowText
    {
        private readonly CellText[] _keyboard, _controller;

        public RowText(KeyAction a, IReadOnlyDictionary<KeyChord, IReadOnlyList<KeyAction>> clashes)
        {
            _keyboard = Cells(KeyDevice.Keyboard, ".k");
            _controller = Cells(KeyDevice.Controller, ".c");
            InspectHit = "##kiln.keys." + a.Id + ".name";  // after the id, as the cells' ".k"/".c": never another row's
            Shared = KeysModel.SharedWith(a, clashes);
            SharedLine = KeysModel.SecondLine(a, Shared);
            // the inspector's clash row cut short shows "<owner>: <action>" whole on hover, in the texts' language
            Named = KeysModel.Named(a);
            OwnerAndName = a.Group.Length == 0 ? Named : KilnText.T("keyspage.owner_action", ("owner", a.Group), ("action", Named));

            CellText[] Cells(KeyDevice device, string suffix)
            {
                // and one more for the cell a second key is added in (SecondCell)
                var result = new CellText[a.Count(device) + (a.FreeSecond(device) is null ? 0 : 1)];
                for (var i = 0; i < result.Length; ++i)
                {
                    var chord = a.On(device, i);
                    var face = device == KeyDevice.Keyboard && a.Emf is { } row ? row.Face :
                        chord.IsNone ? "" : chord.IsPad ? KeysModel.PadWords(chord) : KeyLayout.Show(chord);
                    var inPanel = "##kiln.clash." + a.Id + suffix + Suffix(i);
                    result[i] = new CellText("##kiln.keys." + a.Id + suffix + Suffix(i), CellKey(a.Id, device, i),
                        face, KeysModel.SharedOn(a, device, clashes, i), inPanel + ".name", inPanel + ".cap");
                }
                return result;
            }
        }

        public readonly IReadOnlyList<KeyAction> Shared;
        public readonly string InspectHit;
        public readonly string SharedLine;
        public readonly string Named;
        public readonly string OwnerAndName;
        public CellText At(KeyDevice device, int index = 0) => (device == KeyDevice.Keyboard ? _keyboard : _controller)[index];
    }

    private static readonly RowText NoText = new(new KeyAction("", "", "", KeyChord.None, KeyChord.None, false, false),
        new Dictionary<KeyChord, IReadOnlyList<KeyAction>>());

    private RowText TextOf(KeyAction a) => _text.TryGetValue(a.Id, out var t) ? t : NoText;

    public ShellSection Section => ShellSection.Keys;

    public int Badge => 0;

    public bool AttentionDot
    {
        get
        {
            Refresh();
            return _clashes.Count > 0;
        }
    }

    // ---- the model ----

    // EMF's key rows are read (and allocated) at most every EmfRowsMs, so the tab bar's dot (AttentionDot, every frame) allocates
    // nothing in a steady state; a change made on this page reads them again at once, and so does a change in kiln-emf's settings
    // (its generation, a lock-free read; 0 and never moving without kiln.emf.settings)
    internal const long EmfRowsMs = 250;
    private IReadOnlyList<EmfKeyRow> _emfRows = [];
    private long _emfRowsAt = long.MinValue;
    private uint _emfGeneration;
    private int _emfRevision;

    private IReadOnlyList<EmfKeyRow> EmfRows()
    {
        var now = Environment.TickCount64;
        var generation = EmfSettingsStore.Generation;
        var revision = EmfSettingsStore.Revision;
        if (_emfRowsAt != long.MinValue && now - _emfRowsAt < EmfRowsMs && generation == _emfGeneration
            && revision == _emfRevision && !Capture.Armed) return _emfRows;  // listening: read each frame, a row that locks ends it
        _emfRowsAt = now;
        _emfGeneration = generation;
        _emfRevision = revision;
        return _emfRows = EmfKeyRows.Collect();
    }

    private volatile bool _emfRowsDirty;  // the window thread can submit a key between frames

    private void Refresh()
    {
        var all = KeyBindings.All;
        if (_emfRowsDirty)
        {
            _emfRowsDirty = false;
            _emfRowsAt = long.MinValue;
        }
        var emf = EmfRows();
        var menuKey = KeyBindings.MenuKey;
        var window = ShroudForgeMenu.WindowKey;  // ShroudForge's own window and its key, while it runs
        var language = GameLanguage.Current;
        var stamp = 17L + (window is null ? 0 : StringComparer.Ordinal.GetHashCode(window));
        var sameBindings = all.Count == _builtBindings.Length && string.Equals(_builtLanguage, language, StringComparison.Ordinal);
        // a mod may set Help and ContextLabel from any thread: each is read once here, and the check, the stamp and the rows
        // made below all use that one read (never a second one that a set in between would make differ); the array is kept for
        // the next frame and becomes _builtBindings only when the rows are made again
        if (_reading.Length != all.Count) _reading = new (long Token, UiText? Help, UiText? Label)[all.Count];
        var read = _reading;
        for (var i = 0; i < all.Count; i++)
        {
            var b = all[i];
            var h = b.Help;
            var label = b.ContextLabel;
            read[i] = (b.Token, h, label);
            if (sameBindings && (_builtBindings[i].Token != b.Token || !ReferenceEquals(_builtBindings[i].Help, h) || !ReferenceEquals(_builtBindings[i].Label, label)))
                sameBindings = false;
            stamp = stamp * 31 + b.Token.GetHashCode();
            stamp = stamp * 31 + b.Id.GetHashCode();
            stamp = stamp * 31 + b.Keys.GetHashCode();
            stamp = stamp * 31 + (b.Scope?.GetHashCode() ?? 0);
            stamp = stamp * 31 + (b.Enabled ? 1 : 0);
            stamp = stamp * 31 + (b.AnyModifiers ? 1 : 0);
            stamp = stamp * 31 + (b.WindowOnly ? 1 : 0);
            stamp = stamp * 31 + (b.Description?.GetHashCode() ?? 0);
            stamp = stamp * 31 + (b.Category?.GetHashCode() ?? 0);
            stamp = stamp * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(h);
            stamp = stamp * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(label);
        }
        for (var i = 0; i < emf.Count; i++)
        {
            var r = emf[i];
            stamp = stamp * 31 + HashCode.Combine(r.Id, r.ModName, r.Label, r.Value, r.Default, r.Shared, r.Locked, r.Error);
            stamp = stamp * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(r.Definition);
        }
        // the keyboard layout names punctuation keys (KeyLayout): a switch of layouts shows at once
        stamp = (((stamp * 31 + menuKey.GetHashCode()) * 31 + KilnText.Generation) * 31 + KeyLayout.Stamp().GetHashCode()) * 31 +
                StringComparer.Ordinal.GetHashCode(language);
        if (all.Count + emf.Count == _builtCount && stamp == _builtStamp && sameBindings) return;
        _builtCount = all.Count + emf.Count;
        _builtStamp = stamp;
        _builtLanguage = language;
        var texts = new (string? Help, string? Label)[all.Count];
        for (var i = 0; i < all.Count; i++)
            texts[i] = (KeysModel.HelpOf(read[i].Help, language), KeysModel.LabelOf(read[i].Label, language));
        _builtBindings = read;
        _reading = [];
        _groups = KeysModel.WithWindow(KeysModel.Build(all, texts, menuKey, KilnText.T("keyspage.kiln"), KilnText.T("keyspage.menu"), emf), window);
        if (_confirmGroup is not null && (!_groups.Any(g => g.Name == _confirmGroup && g.CanReset) || GroupOf(_selected)?.Name != _confirmGroup))
            _confirmGroup = null;
        if (Find(_selected) is null) _index = 0;  // a cell of it that went: Tick, which takes the focus along
        _clashes = KeysModel.Clashes(_groups);
        _anyDiffers = _groups.Any(g => g.Actions.Any(a => a.AnyDiffers));
        Reshow();
        var text = new Dictionary<string, RowText>(StringComparer.Ordinal);
        foreach (var g in _groups)
            foreach (var a in g.Actions)
                text.TryAdd(a.Id, new RowText(a, _clashes));
        _text = text;
    }

    // the rows the search and the filters leave
    private void Reshow() => _shown = KeysModel.Filter(_groups, _search, _conflictsOnly, _changedOnly, _clashes);

    private static bool Shows(IReadOnlyList<KeyGroup> groups, string id)
    {
        foreach (var g in groups)
            foreach (var a in g.Actions)
                if (a.Id == id) return true;
        return false;
    }

    // Under a filter a change can take the selected action's row from the list (its last conflict is gone, its keys are the
    // defaults again), and under a search too (its mod changed the name or the context label the term found, kiln#332). A
    // keyboard's or a controller's focus was on that row or on its side panel's buttons, and would be on nothing: it goes to
    // the next row that is left, or to the filter when none is (the first one when only the search is on: never into the
    // search box, whose text field would take the keyboard). The mouse needs no focus: only the wish to give it back to the
    // row's cell ends (it would take the focus when the row shows again). A term the player types changes the list in the
    // same frame as its sorted copy (Search), so this never follows the player's own typing.
    private void FollowFilter(ShellPageContext ctx)
    {
        if (ReferenceEquals(_sortedFrom, _shown) || !(_conflictsOnly || _changedOnly || !string.IsNullOrWhiteSpace(_search)) ||
            Capture.Armed) return;
        if (_selected is not { } id || id == _held || Shows(_shown, id) || !Shows(_sorted, id)) return;
        var wanted = _onCell || _onButtons || _onRowName || _onRowCap || _pendingFocus is not null || _restoreCell;
        _pendingFocus = null;
        _restoreCell = false;
        if (!wanted || !(ctx.NavVisible || ctx.Device == ShellDevice.Gamepad)) return;
        if (Find(KeysModel.NextShown(_sorted, _shown, id)) is not { } next)
        {
            _toFilter = true;
            return;
        }
        if (!next.Accepts(_column)) _column = KeyDevice.Keyboard;
        _selected = next.Id;
        _index = 0;
        _pendingFocus = CellKey(next.Id, _column);
    }

    /// <summary>Tests and the preview: the bindings read again now.</summary>
    internal void RefreshForTests()
    {
        _builtCount = -1;
        Refresh();
    }

    /// <summary>The preview: <paramref name="chord"/> captured for the action's first slot on that device.</summary>
    internal void AskForTests(KeyAction a, KeyDevice device, KeyChord chord)
    {
        (_selected, _column, _index) = (a.Id, device, 0);
        _asked = ChangeOf(a, device, 0, chord);
    }

    /// <summary>Tests: the captured key the page asks about.</summary>
    internal KeyChange? AskedForTests => _asked;

    /// <summary>Tests: the action the side panel shows, with the column and slot of its cell.</summary>
    internal (string? Id, KeyDevice Column, int Index) SelectedForTests => (_selected, _column, _index);

    /// <summary>The preview: the filters as their check boxes would have them.</summary>
    internal void FilterForTests(bool conflictsOnly, bool changedOnly)
    {
        (_conflictsOnly, _changedOnly) = (conflictsOnly, changedOnly);
        Reshow();
    }

    /// <summary>Tests: the search term as the box would have it (the list it leaves), and the box having the keyboard or not.</summary>
    internal void SearchForTests(string term, bool typing = false)
    {
        Refresh();
        _search = term;
        Reshow();
        _searchTyping = typing;
    }

    /// <summary>Tests: the focus goes back to the cell a capture started from.</summary>
    internal bool RestoresCellForTests => _restoreCell;

    /// <summary>Tests: the groups the search leaves.</summary>
    internal IReadOnlyList<KeyGroup> ShownForTests
    {
        get
        {
            Refresh();
            return _shown;
        }
    }

    /// <summary>Tests and the preview: an action of the page by its binding's id.</summary>
    internal KeyAction? Action(string id)
    {
        Refresh();
        return Find(id);
    }

    private KeyAction? Find(string? id)
    {
        if (id is null) return null;
        foreach (var g in _groups)
            foreach (var a in g.Actions)
                if (a.Id == id) return a;
        return null;
    }

    private KeyGroup? GroupOf(string? id) => id is null ? null : _groups.FirstOrDefault(g => g.Actions.Any(a => a.Id == id));

    // ---- the shell's calls ----

    public void Draw(UiDraw ui, ShellPageContext ctx)
    {
        if (!UiWidgets.Available)
        {
            ShellLegacyPages.For(Section).Draw(ui, ctx);
            return;
        }
        var d = _d.Begin(ui, ctx);
        Refresh();
        Tick(ctx);
        FollowFilter(ctx);
        var split = SystemSplit.Of(ctx.Content, d.S);
        _stick = StickPush(ctx.Device == ShellDevice.Gamepad);
        _inspectClick = null;
        // As on Mods, submit the child we are leaving first. ImGui restores the current item's child when
        // it encounters that item, cancelling a request made earlier in the other child.
        var returning = (_onRowName || _onRowCap || _onButtons) && (_pendingFocus is not null || _toFilter || _restoreCell);
        if (returning) DrawInfo(d, split.Info);
        DrawBook(d, split.Book);
        // Apply after all cells: the previously focused cell might be later in the book.
        if (_inspectClick is { } id)
        {
            if (_selected != id) UiGameLook.PlaySound(UiSound.Focus);  // a new selection sounds as a cell's does
            _selected = id;
            if (_confirmGroup is not null && GroupOf(id)?.Name != _confirmGroup) _confirmGroup = null;  // as a cell's focus
            _column = KeyDevice.Keyboard;
            _index = 0;
            _pendingFocus = CellKey(id, _column);
        }
        if (!returning) DrawInfo(d, split.Info);
        _toButtons = _toRows = false;  // a Right the panel did not take (nothing drawn for it) is not kept for a later frame
        if (_searchTyping) ctx.HoldKeys();  // the search has the keyboard (its Esc and B are its own): the shell's keys wait
    }

    /// <summary>Another section, or the menu closed: a captured key nobody confirmed goes, the old one stays.</summary>
    public void Hidden()
    {
        _asked = null;
        Capture.Settle();
    }

    public bool Back(ShellPageContext ctx)
    {
        if (!UiWidgets.Available) return false;
        if (Capture.Armed)
        {
            StopCapture();
            UiGameLook.PlaySound(UiSound.Cancel);
            return true;
        }
        if (_asked is not null)
        {
            Answer(false);
            return true;
        }
        if (_confirmGroup is not null)
        {
            _confirmGroup = null;
            RestoreSelected();
            return true;
        }
        if (_raw)
        {
            _raw = false;
            return true;
        }
        return false;
    }

    public void Hints(ShellHintList hints, ShellPageContext ctx)
    {
        if (!UiWidgets.Available) return;
        if (Capture.Armed)
        {
            hints.Add(ShellHintAction.Back, KilnText.T("keyspage.hint.cancel"));
            return;
        }
        if (_asked is not null)
        {
            // (while asked, a clash row's cap goes to its action as its name does)
            hints.Add(ShellHintAction.Back, KilnText.T("keyspage.hint.cancel"));
            hints.Add(ShellHintAction.Confirm, KilnText.T(_onButtons || _onRowName || _onRowCap ? "shell.hints.choose" : "keyspage.hint.rebind"));
            return;
        }
        hints.Add(ShellHintAction.Search, KilnText.T("shell.hints.search"));
        hints.Add(ShellHintAction.Scroll, KilnText.T("shell.hints.scroll"));
        hints.Add(ShellHintAction.Confirm, KilnText.T(_onButtons || _onRowName ? "shell.hints.choose" : "keyspage.hint.rebind"));
    }

    public bool Open(string target, ShellPageContext ctx)
    {
        // "binding:<id>": that action selected and focused
        if (!target.StartsWith("binding:", StringComparison.Ordinal)) return false;
        Refresh();
        var id = target["binding:".Length..];
        if (Find(id) is null) return false;
        if (!Shows(_shown, id))
        {
            // never hidden by a term or a filter; no scroll to the top: the focus brings the cell into view
            _search = "";
            _conflictsOnly = _changedOnly = false;
            Reshow();
        }
        _from = null;
        _changed = null;
        _held = null;
        _selected = id;
        _column = KeyDevice.Keyboard;
        _index = 0;
        _pendingFocus = CellKey(id, KeyDevice.Keyboard);
        return true;
    }

    private string? _pendingFocus;
    private string? _inspectClick;

    // ---- capture ----

    // the new second key's cell the capture was armed on: its column, and the cell the player came from
    private (string Id, KeyDevice Device, int From)? _second;
    private bool _focusListening;  // the next draw of that new cell gives it the focus: it was not on the page before

    // The new second key's cell, under its column's listed ones: from "Add a second key" while it listens and while its key is
    // asked about. A binding that has its second key meanwhile lists it (FreeSecond is null then).
    private bool SecondCell(KeyAction a, KeyDevice d) =>
        _second is { } s && s.Id == a.Id && s.Device == d && Capture.Waiting && Capture.Index == a.Count(d) && a.FreeSecond(d) is not null;

    private int CellsOf(KeyAction a, KeyDevice d) => a.Count(d) + (SecondCell(a, d) ? 1 : 0);

    // The keys in the column's other cells: the action has them already, so a capture refuses them. The cell's own key again
    // changes nothing and is not one of them.
    private static KeyChord[] OtherKeys(KeyAction a, KeyDevice device, int index)
    {
        var own = a.On(device, index);
        var others = new List<KeyChord>();
        for (var i = 0; i < a.Count(device); i++)
            if (i != index && a.On(device, i) is { IsNone: false } key && key != own) others.Add(key);
        return [.. others];
    }

    // index: a listed slot of the column, or its count for a new second key
    internal void StartCapture(KeyAction a, KeyDevice device, int index = 0)
    {
        var second = index == a.Count(device) && a.FreeSecond(device) is not null;
        if (!a.Accepts(device) || ((uint)index >= a.Count(device) && !second)) return;
        // Each window callback keeps the action and capture it was armed with. A late press can't take a newer row's key.
        Capture.Cancel();
        var capture = Capture = new KeyCapture();
        StepForTests?.Invoke("replaced");
        // a question goes with a new capture; dropped after the capture is replaced, so that a press the old capture took on the
        // window thread just now either sees the new one and drops its own question (Ask), or has asked already and is dropped here
        _asked = null;
        _from = null;  // the row's own press sets it again, after this
        capture.Arm(a.Id, device, single: a.Emf is not null, modifierOnly: a.ClickModifier, index: index,
            others: OtherKeys(a, device, index));
        var from = index;
        if (second)
            from = _selected == a.Id && _column == device && (uint)_index < (uint)index ? _index
                : _second is { } was && was.Id == a.Id && was.Device == device ? was.From : 0;
        _second = second ? (a.Id, device, from) : null;
        _focusListening = second;
        _selected = a.Id;
        _column = device;
        _index = index;
        _captureAction = a;
        _holdFrames = 2;
        _captureCell = CellKey(a.Id, device, from);  // where Cancel goes back to: the new cell goes with the capture
        UiEngine.ArmCapture(new UiEngine.CaptureBox(BoxId, (vk, scan, mods, down, controller, disconnected) =>
            Take(capture, a, vk, scan, mods, down, controller, disconnected)));
        UiGameLook.PlaySound(UiSound.Click);
    }

    private KeyAction? _captureAction;

    // ---- a captured key asks first (#335) ----

    /// <summary>A captured key the player has not answered for: the action and slot it was captured for, the key there then
    /// and the new one.</summary>
    internal sealed record KeyChange(KeyAction Action, KeyDevice Device, int Index, KeyChord Old, KeyChord New);

    private volatile KeyChange? _asked;   // set by the window thread (Take), answered and dropped by the render thread
    private KeyChange? _askedSeen;        // the question the focus was given to
    private bool _focusAsked;             // the next draw of its buttons gives the safe one the focus
    private bool _showAsked;              // and the one after it shows that focus: ImGui gives Enter only to one it shows

    /// <summary>Tests: runs at the points where the window thread's press and the render thread's capture hand over
    /// ("asking": a press's capture took its key and the question is not up yet; "asked": it is up and the press has not yet
    /// checked its capture; "replaced": a capture was replaced or ended and its question not yet dropped), so a test can put
    /// the other thread's step exactly there.</summary>
    internal Action<string>? StepForTests;

    // The key captured for that slot as a question; null for the same key again, which changes nothing, so nothing is asked.
    private static KeyChange? ChangeOf(KeyAction action, KeyDevice device, int index, KeyChord chord)
    {
        var old = action.On(device, index);
        return chord == old ? null : new KeyChange(action, device, index, old, chord);
    }

    // The captured key becomes a question (the window thread's press, or the render thread's look at a shoulder button let go).
    // A press for a capture the page has replaced or ended meanwhile (StartCapture: the player chose the cell again;
    // StopCapture: Cancel rebind, Back, a filter, the search) asks nothing: its question would stand for a key nobody is
    // choosing any more, and could come up after that capture was cancelled. The exchange is a full fence: either the new
    // capture is seen here, or the render thread's drop of the question comes after.
    private void Ask(KeyAction action, KeyChord chord, KeyCapture capture)
    {
        if (ChangeOf(action, capture.Device, capture.Index, chord) is not { } q)
        {
            capture.Settle();  // the same key again: nothing is asked, so nothing waits
            return;
        }
        StepForTests?.Invoke("asking");
        Interlocked.Exchange(ref _asked, q);
        StepForTests?.Invoke("asked");
        if (!ReferenceEquals(Capture, capture)) Interlocked.CompareExchange(ref _asked, null, q);
    }

    /// <summary>The player's answer to the captured key: <paramref name="change"/> takes it, else the old one stays.</summary>
    internal void Answer(bool change) => Answer(change, null);

    // shown: the question a side panel's button answers (only that one: the panel drew it), null for whichever is asked (Back)
    private void Answer(bool change, KeyChange? shown)
    {
        var q = shown is null ? Interlocked.Exchange(ref _asked, null)
            : ReferenceEquals(Interlocked.CompareExchange(ref _asked, null, shown), shown) ? shown : null;
        if (q is null) return;
        _restoreCell = true;
        // a confirmed second key's cell stays, so the focus goes back to it; else to the cell the player came from
        if (change && _second is { } s && s.Id == q.Action.Id && s.Device == q.Device) _captureCell = CellKey(q.Action.Id, q.Device, q.Index);
        Capture.Settle();
        if (change) Apply(q);
        else UiGameLook.PlaySound(UiSound.Cancel);
    }

    // Each frame: a question that no longer fits what is on the page goes with its key unchanged (another action or cell was
    // chosen, a capture listens again, its binding went or got another key, a filter or a search took its row); a new one takes
    // the focus.
    private void TickAsked()
    {
        if (_asked is not { } q)
        {
            _askedSeen = null;
            _focusAsked = _showAsked = false;
            return;
        }
        // (a clash row's action, or the one the panel is kept on after a row's change, may have no row in the list: the
        // question is the panel's)
        if (Capture.Armed || _selected != q.Action.Id || _column != q.Device || _index != q.Index ||
            !(q.Action.Id == _held || q.Action.Id == _from?.Row || Shows(_shown, q.Action.Id)) ||
            !Available(q.Action) || Find(q.Action.Id)?.On(q.Device, q.Index) != q.Old)
        {
            Interlocked.CompareExchange(ref _asked, null, q);
            Capture.Settle();
            _askedSeen = null;
            _focusAsked = _showAsked = false;
            return;
        }
        if (ReferenceEquals(_askedSeen, q)) return;
        _askedSeen = q;
        _focusAsked = true;
        _restoreCell = false;
    }

    private bool CaptureAvailable() => _captureAction is { } a && Available(a);

    // the action is still there and may be given a key: the same registration, an EMF setting that is not locked
    private bool Available(KeyAction a)
    {
        if (a.Emf is not { } row)
            return a.Menu || (KeyBindings.Find(a.Id) is { } current && (a.BindingToken == 0 || current.Token == a.BindingToken));
        return Find(a.Id)?.Emf is { Locked: null } currentEmf && ReferenceEquals(row.Definition, currentEmf.Definition);
    }

    private void StopCapture(bool restoreCell = true)
    {
        Capture.Cancel();
        // as StartCapture: a press the ended capture took on the window thread just now (Cancel rebind clicked as a key went
        // down) sees the capture replaced and drops its own question, or has asked already and is dropped here
        Capture = new KeyCapture();
        StepForTests?.Invoke("replaced");
        _asked = null;
        _captureAction = null;
        if (UiEngine.CaptureId == BoxId) UiEngine.ArmCapture(null);
        _restoreCell = restoreCell;
    }

    // The window thread: a press while the capture box is armed.
    private UiEngine.CaptureResult Take(KeyCapture capture, KeyAction a, uint vk, uint scan, KeyMods mods, bool down, int controller, bool disconnected)
    {
        if (!capture.Armed) return UiEngine.CaptureResult.Done;
        // the menu's key is never the wheel (it would close the menu while you scroll it): refused, keep waiting
        if (a.Menu && MouseKeys.IsWheel(vk)) return UiEngine.CaptureResult.Pass;
        if (a.Window is not null && (MouseKeys.IsButton(vk) || MouseKeys.IsWheel(vk)))
            return MouseKeys.IsWheel(vk) ? UiEngine.CaptureResult.Pass : UiEngine.CaptureResult.Refused;
        switch (capture.Take(vk, scan, mods, out var chord, down, controller, disconnected))
        {
            case CaptureStep.Cancel:
                return UiEngine.CaptureResult.Done;
            case CaptureStep.Bind:
                Ask(a, chord, capture);
                return UiEngine.CaptureResult.Done;
            case CaptureStep.Pass:
                return UiEngine.CaptureResult.Pass;
            default:
                return UiEngine.CaptureResult.Refused;
        }
    }

    // The new key, once the player confirmed it: in use now, keybinds.json written on a worker (KeyBindings.RebindSoon). A
    // binding that went meanwhile (its mod unloaded) gets nothing: keybinds.json would keep a key for a binding nobody has.
    private void Apply(KeyChange q)
    {
        var (action, chord) = (q.Action, q.New);
        if (action.Emf is { } row)
        {
            ApplyEmf(row, chord);
            return;
        }
        var id = action.Id;
        if (id != KeyBindings.MenuId)
        {
            if (KeyBindings.Find(id) is not { } current) return;
            if (action.BindingToken != 0 && current.Token != action.BindingToken) return;
        }
        var shown = chord.IsPad ? KeysModel.PadWords(chord) : KeyLayout.Show(chord);
        // a cell past the column's slots adds the second key: never the action's own key
        var slot = action.Slot(q.Device, q.Index) ?? (q.Index == action.Count(q.Device) ? action.FreeSecond(q.Device) : null);
        if (slot is not null && !action.OneKey
            ? KeyBindings.EditSlot(id, slot.Id, chord, saveNow: false, action.BindingToken)
            : KeyBindings.RebindSoon(id, chord, token: action.BindingToken))
            Hud.Toast(KilnText.T("keyspage.toast.bound", ("action", action.PromptName), ("key", shown)), ToastKind.Success, 2.5);
        else if (id == KeyBindings.MenuId)
            Hud.Toast(KilnText.T(chord.IsPad ? "keys.toast.pad_menu" : "keys.toast.wheel_menu", ("key", shown)), ToastKind.Warning, 4);
    }

    // An EMF mod's key: the setting's text through the Settings page's channel (EmfSettingsStore.Change); the row shows the new
    // key at once and takes it back when the command cannot be sent.
    private void ApplyEmf(EmfKeyRow row, KeyChord chord)
    {
        if (EmfKeys.NameOf(chord) is not { } name) return;
        // Acceptance only queues the change. The row shows the result when the writer finishes.
        if (!EmfKeyRows.Set(row, name, out var why)) Hud.Toast(why, ToastKind.Warning, 4);
        _emfRowsDirty = true;
    }

    private bool ResetEmf(EmfKeyRow row)
    {
        var accepted = EmfKeyRows.Reset(row, out var why);
        _emfRowsDirty = true;
        if (!accepted) Hud.Toast(why, ToastKind.Warning, 4);
        return accepted;
    }

    private int _holdFrames;  // frames the page still holds the shell's keys after a capture ended

    /// <summary>Each frame the page draws (also the tests' frame): the capture box stays armed while this page draws
    /// (UiEngine drops it otherwise), a shoulder button let go alone binds it, and the page holds the shell's keys while it
    /// listens and for two frames after: kiln.ui hands every Escape (and the pad's B) to ImGui too, even the one that
    /// cancelled the capture, so the shell must not also go Back on it, nor Q / E switch sections. The capture ends when the
    /// shell's confirmation comes up (the next key is the confirmation's) and when its binding went (its mod unloaded).</summary>
    internal void Tick(ShellPageContext ctx)
    {
        if (Capture.Armed && (ctx.ModalUp || !CaptureAvailable()))
            StopCapture();
        if (Capture.Armed && UiEngine.CaptureId != BoxId)
        {
            // the box went (the menu closed, a text field took the keyboard) or a press ended it: the focus goes back to the
            // cell, unless the search box is where the player is typing
            Capture.Cancel();
            _restoreCell = !_searchTyping;
        }
        else if (!Capture.Armed && UiEngine.CaptureId == BoxId) UiEngine.ArmCapture(null);
        if (Capture.Armed)
        {
            UiEngine.CaptureDrawn(BoxId);
            if (Capture.Held != 0 && _captureAction is { } action && Capture.Released(PadHeld(), out var chord))
            {
                Ask(action, chord, Capture);
                UiEngine.ArmCapture(null);
                _restoreCell = true;
            }
        }
        if (!Capture.Armed && _captureAction is not null)
        {
            // a new second key's cell that got a key is still there: the question's buttons take the focus, not the old cell
            // (a clash row's capture puts the focus back itself, Return: never on the row action's cell)
            if (_from is null) _restoreCell = !_searchTyping && !(Capture.Waiting && Capture.Index >= _captureAction.Count(Capture.Device));
            _captureAction = null;
        }
        TickAsked();
        Return(ctx);
        // the new cell went (Cancel, the question's Cancel): the panel is the column's cell the player came from; so did a second
        // key's own cell (the owner's reset, the mod's ResetSlot): the column's first. A keyboard's or a controller's focus was
        // on that cell, or on the panel's buttons for it, and goes along; no wish to focus the cell that went stays.
        if (Find(_selected) is { } shown && _index >= CellsOf(shown, _column))
        {
            var gone = CellKey(shown.Id, _column, _index);
            _index = _second is { } s && s.Id == shown.Id && s.From < CellsOf(shown, _column) ? s.From : 0;
            var left = CellKey(shown.Id, _column, _index);
            if (_captureCell == gone) _captureCell = left;
            if (_pendingFocus == gone) _pendingFocus = left;
            else if (_pendingFocus is null && !_restoreCell && (_onCell || _onButtons) &&
                     (ctx.NavVisible || ctx.Device == ShellDevice.Gamepad))
                _pendingFocus = left;
        }
        if (Capture.Armed) _holdFrames = 2;
        else if (_holdFrames > 0) _holdFrames--;
        else return;
        ctx.HoldKeys();
    }

    // A capture a clash row's cap started has ended (confirmed, kept, cancelled, its action gone): the panel shows the action
    // it listed again, with its cell, and a keyboard's or a controller's focus goes back to the row's cap or, where the row is
    // gone (the clash is solved), to the first row that is left, else to that action's cell.
    private void Return(ShellPageContext ctx)
    {
        if (_from is not { } from || Capture.Waiting || _asked is not null) return;
        _from = null;
        var wanted = !_searchTyping && (_restoreCell || _onButtons || _onRowName || _onRowCap);
        _restoreCell = false;
        _captureCell = null;
        _changed = (from.Shown, from.Row, from.RowColumn, from.RowSlot);
        var shown = Find(from.Shown);
        if (from.Shown is null || shown is not null)
        {
            (_selected, _column) = (from.Shown, from.Column);
            _index = shown is null ? 0 : Math.Min(from.Index, CellsOf(shown, from.Column) - 1);
            _held = from.Shown;
        }
        if (!wanted || !(ctx.NavVisible || ctx.Device == ShellDevice.Gamepad)) return;
        var rows = Controls(PanelRows(Find(_selected)), _selected);
        if (rows.Any(t => t.Cap == from.Cap)) _pendingRow = from.Cap;
        else if (FirstControl(rows) is { } first) _pendingRow = first;
        else if (Find(_selected) is { } a) BackToCell(a);
    }

    // The controller buttons held now: kiln.ui's input snapshot and the game's poll of every controller. The snapshot alone
    // is not enough: it hides a press a subscriber kept (input.cpp: `fed`), and the capture box keeps the LB, RB, LT, RT, LS or RS
    // it holds for a combination, so a held RT never showed there and the capture bound it alone after UnseenReleaseMs
    // (Steam Deck report, 0.2.0-dev.32.38: RT + RB took only RT). The poll (PadInput) has every button as the pad reads it.
    internal static PadButtons PadHeld()
    {
        var input = UiWidgets.Input;
        var held = input.Live ? input.PadHeld : PadButtons.None;
        if (!PadInput.Available) return held;
        for (var i = 0; i < PadInput.Controllers; i++)
        {
            var st = PadInput.Read(i);
            if (st.Connected) held |= st.Buttons;
        }
        return held;
    }

    // The left stick tilted this frame (1 right, -1 left: KeysModel.StickTilt), once per tilt; 0 while it stays tilted, and
    // without a controller in use (the keyboard and the mouse never read it). ImGui's navigation moves with the stick as with
    // the D-pad, so a controller reaches the side panel's buttons, and leaves them, either way.
    private int StickPush(bool gamepad)
    {
        var now = 0;
        if (gamepad)
            for (var i = 0; i < PadInput.Controllers && now == 0; i++)
                if (PadInput.Read(i) is { Connected: true } st) now = KeysModel.StickTilt(st.LeftStick);
        var push = now != _stickWas ? now : 0;
        _stickWas = now;
        return push;
    }

    private static string Suffix(int index) => index == 0 ? "" : "." + index;
    private static string CellKey(string id, KeyDevice device, int index = 0) =>
        "keys:" + id + (device == KeyDevice.Keyboard ? ":k" : ":c") + Suffix(index);

    // ---- the book: the bindings ----

    private void DrawBook(SystemDraw d, PageRect b)
    {
        var ui = d.Ui;
        d.At(b.X, b.Y);
        ui.PlaceNextWidget(b.X, b.Y, b.Right, b.Bottom);
        if (!ui.BeginGamePanel("##kiln.keys.book", UiPanelStyle.Book)) return;
        try
        {
            var title = KilnText.T("keyspage.title");
            var headBottom = d.Head(b, title, null);
            var searchTop = headBottom - d.U(SearchLift);
            var bodyTop = Filters(d, b, title, searchTop) + d.U(SearchGap);
            Search(d, b.X + d.U(SearchX), b.Right - d.U(SearchX), searchTop);
            var footH = d.U(58);
            var footTop = b.Bottom - footH;
            Body(d, new PageRect(b.X + d.U(1), bodyTop, b.Width - d.U(2), Math.Max(d.U(40), footTop - bodyTop)));
            d.Rule(b.X + d.U(30), b.Right - d.U(30), footTop, UiToken.Rule, 0.8f);
            // the foot's line (the inspector and the hint bar say what a capture waits for)
            var foot = KilnText.T("keyspage.foot.idle");
            var (fw, fh) = d.Measure(foot, GameTextStyle.UiSecondary, 17);
            d.Text(b.X + d.U(30), footTop + (footH - fh) / 2, foot, GameTextStyle.UiSecondary, 17, UiToken.Muted);
            // and what the mark in a cell means, on its right, while there is one (left out where the line has no room for it)
            var mark = KilnText.T("keyspage.not_default");
            var mw = d.Measure(mark, GameTextStyle.UiSecondary, 17).W;
            var mx = b.Right - d.U(30) - mw;
            if (_anyDiffers && mx - d.U(MarkUnits + 8 + 24) >= b.X + d.U(30) + fw)
            {
                Mark(d, mx - d.U(MarkUnits + 8), footTop + (footH - d.U(MarkUnits)) / 2);
                d.Text(mx, footTop + (footH - fh) / 2, mark, GameTextStyle.UiSecondary, 17, UiToken.Muted);
            }
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    /// <summary>Where the filters' check boxes stand (<see cref="FilterPlaces"/>): beside the title or on a line of their own
    /// (OwnLine), there side by side or one under the other (Stacked), with their shorter words (Short); each box's place and
    /// width in units from the page line's left end (a stacked box's place is on its own line).</summary>
    internal readonly record struct FilterPlace(bool OwnLine, bool Stacked, bool Short, float Conflicts, float ConflictsWidth,
        float Changed, float ChangedWidth);

    /// <summary>Where the filters' check boxes stand on the page's line (<paramref name="line"/> units), each box as wide as
    /// its words and its box (<paramref name="conflicts"/> and <paramref name="changed"/>, or the shorter words'
    /// <paramref name="conflictsShort"/> and <paramref name="changedShort"/>): at the line's right end beside the title
    /// (<paramref name="title"/> wide) when both fit there whole; else on a line of their own from its left, with their words
    /// or, where those do not fit side by side (the largest Kiln size with a large text scale, a long translation), with the
    /// shorter ones; else one under the other, each with the words that fit the line. Only a word longer than the whole line
    /// is cut.</summary>
    internal static FilterPlace FilterPlaces(float line, float title, float conflicts, float changed, float conflictsShort,
        float changedShort)
    {
        if (title + 24 + conflicts + FilterGap + changed <= line)
            return new(false, false, false, line - changed - FilterGap - conflicts, conflicts, line - changed, changed);
        if (conflicts + FilterGap + changed <= line) return new(true, false, false, 0, conflicts, conflicts + FilterGap, changed);
        if (conflictsShort + FilterGap + changedShort <= line)
            return new(true, false, true, 0, conflictsShort, conflictsShort + FilterGap, changedShort);
        var brief = conflicts > line || changed > line;
        return brief
            ? new(true, true, true, 0, Math.Min(conflictsShort, line), 0, Math.Min(changedShort, line))
            : new(true, true, false, 0, conflicts, 0, changed);
    }

    // The filters over the list (#334, #336), beside the title or under the search; answers where the list may start.
    private float Filters(SystemDraw d, PageRect b, string title, float searchTop)
    {
        var searchBottom = searchTop + d.U(SearchH);
        string conflicts = KilnText.T("keyspage.only_conflicts"), changed = KilnText.T("keyspage.only_changed");
        string conflictsShort = KilnText.T("keyspage.only_conflicts_short"), changedShort = KilnText.T("keyspage.only_changed_short");
        float Width(string label) => d.Measure(label, GameTextStyle.UiControl).W / d.S + FilterChrome;
        var caps = title.ToUpper(System.Globalization.CultureInfo.CurrentCulture);
        var at = FilterPlaces(b.Width / d.S - 2 * SearchX, d.Measure(caps, GameTextStyle.UiScreenTitle, 46).W / d.S, Width(conflicts),
            Width(changed), Width(conflictsShort), Width(changedShort));
        if (at.Short) (conflicts, changed) = (conflictsShort, changedShort);
        // beside the title: level with it (UiKit.BookHead's place for a counter)
        var top = at.OwnLine ? searchBottom + d.U(FilterLineGap)
            : b.Y + d.U(26 + 4) + (d.Line(GameTextStyle.UiScreenTitle, 46) - d.U(FilterH)) / 2;
        var changedTop = at.Stacked ? top + d.U(FilterH + FilterLineGap) : top;
        var left = b.X + d.U(SearchX);
        // "###": the id is the box's alone, whichever words it shows (long, short, cut, another language), so the focus stays
        var noneOn = !_conflictsOnly && !_changedOnly;
        var flipped = Filter("###kiln.keys.conflicts", conflicts, ConflictsFocus, ref _conflictsOnly, at.Conflicts, at.ConflictsWidth, top);
        flipped |= Filter("###kiln.keys.changed", changed, ChangedFocus, ref _changedOnly, at.Changed, at.ChangedWidth, changedTop);
        _toFilter = false;
        if (flipped)
        {
            if (Capture.Armed) StopCapture(restoreCell: false);  // its row may go: no key is taken for a row nobody sees
            _held = null;  // the panel follows the list again
            Reshow();
            _toTop = true;
        }
        return at.OwnLine ? changedTop + d.U(FilterH) : searchBottom;

        bool Filter(string id, string label, string focus, ref bool on, float x, float width, float y)
        {
            // the row that had the focus left the list (FollowFilter): the box that is on takes it, the first one when none is
            if (d.Ctx.WantsFocus(focus) || (_toFilter && (on || (noneOn && focus == ConflictsFocus))))
            {
                d.Ui.FocusKeyboardHere();
                _toFilter = false;
            }
            d.Ui.PlaceNextWidget(left + d.U(x), y, left + d.U(x + width), y + d.U(FilterH));
            var changedNow = d.Ui.CheckOption(d.Fit(label, GameTextStyle.UiControl, 0, d.U(width - FilterChrome) + 1) + id, ref on);
            if (d.Ui.LastWidget.Focused) d.Ctx.Focused(focus);
            return changedNow;
        }
    }

    /// <summary>What an empty list says: the search found no mod and no action, no shortcut is what the one filter lists, none is both
    /// filters', or none is the search's and the filters'.</summary>
    internal static string EmptyText(string search, bool conflictsOnly, bool changedOnly) => KilnText.T(
        !conflictsOnly && !changedOnly ? "keyspage.no_match"
        : !string.IsNullOrWhiteSpace(search) ? "keyspage.no_filtered"
        : conflictsOnly && changedOnly ? "keyspage.no_both"
        : conflictsOnly ? "keyspage.no_conflicts" : "keyspage.no_changed");

    // The mark of a key that is not its default (MarkUnits), its top left corner at (x, y): on a dark ring, so it shows on an
    // ember cell too.
    private static void Mark(SystemDraw d, float x, float y)
    {
        float w = d.U(MarkUnits), ring = d.U(2);
        d.Ui.DrawRect(UiLayer.Window, x - ring, y - ring, x + w + ring, y + w + ring, d.C(UiToken.PanelDark), w / 2 + ring);
        d.Ui.DrawRect(UiLayer.Window, x, y, x + w, y + w, d.C(UiToken.CaptionGold), w / 2);
    }

    // The search over the list: the mods whose name has the term (any case) stay, each with its bindings, and of the other mods
    // the bindings whose name or context label has it (KeysModel.Filter, kiln#332); empty shows every one.
    // Esc in the box clears a term and then leaves the box (kiln.ui's search field), and while it has the keyboard the shell's
    // keys wait (Draw): what is typed is text, never a binding's key (UiEngine.Key lets no press through to bindings or a
    // capture while a text field has the keyboard), and a capture that was listening ends instead of taking the first letter.
    // Beside it, the sort selector (the Installed Mods page's choices): the groups the search leaves in its order, sorted again
    // when they, the choice or what is known of the mods changed (a choice starts the list at its top).
    private void Search(SystemDraw d, float x0, float x1, float top)
    {
        var ui = d.Ui;
        var ctx = d.Ctx;
        var sortLeft = x1 - _sort.Width(ui, d.S, x1 - x0);
        if (ctx.WantsFocus(SearchFocus)) ui.FocusKeyboardHere();
        // Use the same short word as the search shortcut when the full prompt would run into the selector.
        var hint = KilnText.T("keyspage.search");
        var chrome = d.U(SearchHintChrome + ModListSort.Gap);
        if (d.Measure(hint, GameTextStyle.UiPlaceholder).W + chrome > sortLeft - x0)
        {
            hint = KilnText.T("shell.hints.search");
            var need = x0 + chrome + d.Measure(hint, GameTextStyle.UiPlaceholder).W;
            sortLeft = Math.Max(sortLeft, Math.Min(need, x1 - d.U(PageMods.SelectMinW)));
        }
        var fieldRight = sortLeft - d.U(ModListSort.Gap);
        ui.PlaceNextWidget(x0, top, fieldRight, top + d.U(SearchH));
        var term = _search;
        if (ui.SearchField("##kiln.keys.search", ref term, hint))
        {
            _search = term;
            _held = null;
            Reshow();
            _toTop = true;  // a new search starts at its first match
        }
        var st = ui.LastWidget;
        if (st.Focused || st.Active) ctx.Focused(SearchFocus);
        _searchTyping = st.Active;
        if (_searchTyping && Capture.Armed) StopCapture(restoreCell: false);
        var previous = _sort.Mode;
        if (_sort.Draw(ui, ctx, "##kiln.keys.sort", "keys.sort", sortLeft, top, x1, top + d.U(SearchH)))
        {
            _sortedFrom = null;
            if (previous != _sort.Mode) _toTop = true;
        }
        // the open list's keys are its own: a capture that was listening ends (the box is no text field, so its arrows and
        // Enter would reach the capture as the action's new key), and the focus stays on the selector
        if (_sort.Open && Capture.Armed) StopCapture(restoreCell: false);
        if (!ReferenceEquals(_sortedFrom, _shown))
        {
            _sortedFrom = _shown;
            _sorted = SortGroups(_shown, _sort);
        }
    }

    /// <summary>The groups in <paramref name="sort"/>'s order. Kiln's group (the one with the menu's key) stays first; a group
    /// is a category, which may hold several mods' actions: it stays whole, in its own order, at the place of the first mod that
    /// registered one of its actions (a group of Kiln's own actions only has no mod: after the known ones in load order, last
    /// by author or by date).</summary>
    internal static IReadOnlyList<KeyGroup> SortGroups(IReadOnlyList<KeyGroup> groups, ModListSort sort)
    {
        if (groups.Count < 2) return groups;
        var pinned = groups[0].Actions.Any(a => a.Menu);
        var rest = sort.Sort(pinned ? groups.Skip(1).ToArray() : groups, g => g.Name,
            g => g.Actions.FirstOrDefault(a => a.OwnerId is not null)?.OwnerId);
        return pinned ? [groups[0], .. rest] : rest;
    }

    // The scrolled body: the caption, the column heads, each owner's caption and its rows.
    private void Body(SystemDraw d, PageRect r)
    {
        var ui = d.Ui;
        d.At(r.X, r.Y);
        var open = ui.BeginChild("##kiln.keys.body", r.Width, r.Height, UiChildFlags.NavFlattened, UiWindowFlags.NoScrollbar | UiWindowFlags.NoBackground);
        try
        {
            if (!open) return;
            var c = ui.Cursor;
            var top = c.WindowY - c.ScrollY;  // content space -> screen
            float x0 = c.WindowX + d.U(31), x1 = c.WindowX + c.WindowWidth - d.U(31);
            var y = d.Divider(x0, x1, top, KilnText.T("keyspage.caption")) - d.U(4);
            // the column heads (style.css .bindrow.columns: 40 units, muted capitals)
            var (ctrl0, ctrl1, key0, key1) = Columns(d, x0, x1);
            var (_, hh) = d.Measure("A", GameTextStyle.UiCaption, 14);
            var hy = y + (d.U(40) - hh) / 2;
            d.Text(x0 + d.U(10), hy, KilnText.T("keyspage.col.action").ToUpper(System.Globalization.CultureInfo.CurrentCulture), GameTextStyle.UiCaption, 14, UiToken.Muted);
            d.Text(key0, hy, KilnText.T("keyspage.col.keyboard").ToUpper(System.Globalization.CultureInfo.CurrentCulture), GameTextStyle.UiCaption, 14, UiToken.Muted);
            d.Text(ctrl0, hy, KilnText.T("keyspage.col.controller").ToUpper(System.Globalization.CultureInfo.CurrentCulture), GameTextStyle.UiCaption, 14, UiToken.Muted);
            y += d.U(40);
            d.Rule(x0, x1, y - d.U(1), UiToken.Rule, 0.6f);
            var view0 = c.WindowY;
            var view1 = c.WindowY + c.WindowHeight;
            var first = true;
            if (_shown.Count == 0)
            {
                y += d.U(CaptionOver);
                d.Text(x0 + d.U(10), y, d.Fit(EmptyText(_search, _conflictsOnly, _changedOnly), GameTextStyle.UiBody, 22, x1 - x0 - d.U(10)), GameTextStyle.UiBody, 22, UiToken.Muted);
                y += d.Line(GameTextStyle.UiBody, 22);
            }
            foreach (var g in _sorted)
            {
                // the owner's caption, close over its rows (CaptionOver, CaptionUnder)
                y += d.U(CaptionOver);
                var cap = g.Name.ToUpper(System.Globalization.CultureInfo.CurrentCulture);
                var ch = d.Line(GameTextStyle.UiCaption, 16);
                if (y + ch > view0 && y < view1) d.Text(x0, y, d.Fit(cap, GameTextStyle.UiCaption, 16, x1 - x0), GameTextStyle.UiCaption, 16, UiToken.CaptionGold);
                y += ch + d.U(CaptionUnder);
                foreach (var a in g.Actions)
                {
                    y = Row(d, a, x0, x1, y, view0, view1, key0, key1, ctrl0, ctrl1, first);
                    first = false;
                }
            }
            // the content's end, so ImGui scrolls to it
            d.At(x0, y + d.U(24));
            ui.Selectable("##kiln.keys.end", false, 1, 1, UiSelectableFlags.Disabled);
            var after = ui.Cursor;
            if (_toTop)
            {
                _toTop = false;
                d.Kit.ScrollTo(0);
            }
            d.ScrollRail(c.WindowX + c.WindowWidth - d.U(12), c.WindowY + d.U(6), c.WindowY + c.WindowHeight - d.U(6), after.ScrollY, after.ScrollMaxY);
        }
        finally
        {
            ui.EndChild();
        }
    }

    // style.css .bindrow: minmax(0, 1fr) 146 135 with 12-unit gaps and 10-unit padding; no widths a player drags: the key
    // columns grow to the widest key in the list (KeysModel.Columns), the action's name takes the rest and is cut with "…"
    private (float Ctrl0, float Ctrl1, float Key0, float Key1) Columns(SystemDraw d, float x0, float x1)
    {
        // measured again only when the bindings, the scale or the type change (not each frame)
        if (_columnsOf != (_builtStamp, d.S, d.T.Revision))
        {
            _columnsOf = (_builtStamp, d.S, d.T.Revision);
            float widestKey = 0, widestPad = 0;
            foreach (var g in _groups)
                foreach (var a in g.Actions)
                {
                    var text = TextOf(a);
                    for (var i = 0; i < a.Count(KeyDevice.Keyboard); i++)
                        widestKey = Math.Max(widestKey, d.Measure(text.At(KeyDevice.Keyboard, i).Face, GameTextStyle.UiKeycap).W / d.S + 12);
                    for (var i = 0; i < a.Count(KeyDevice.Controller); i++)
                        if (KeysModel.Glyph(a.On(KeyDevice.Controller, i)) is null)
                            widestPad = Math.Max(widestPad, d.Measure(text.At(KeyDevice.Controller, i).Face, GameTextStyle.UiControl, 19).W / d.S);
                }
            _columns = (widestKey, widestPad);
        }
        var (keyW, padW) = KeysModel.Columns(_columns.Keyboard, _columns.Controller, (x1 - x0) / d.S);
        var ctrl1 = x1 - d.U(10);
        var ctrl0 = ctrl1 - d.U(padW);
        var key1 = ctrl0 - d.U(12);
        return (ctrl0, ctrl1, key1 - d.U(keyW), key1);
    }

    private float Row(SystemDraw d, KeyAction a, float x0, float x1, float y, float view0, float view1, float key0, float key1,
        float ctrl0, float ctrl1, bool first)
    {
        var rowText = TextOf(a);
        var shared = rowText.Shared;
        var clashing = shared.Count > 0;
        var twoLines = rowText.SharedLine.Length > 0 || a.Subtitle != null;
        int keys = CellsOf(a, KeyDevice.Keyboard), pads = CellsOf(a, KeyDevice.Controller);
        var count = Math.Max(keys, pads);
        var step = d.U(RowHeightUnits(false, PageSettings.Grow(d.T)));
        var h = d.U(RowHeightUnits(twoLines, PageSettings.Grow(d.T))) + (count - 1) * step;
        float nx = x0 + d.U(10), nameRoom = Math.Max(0, key0 - d.U(12) - nx);
        // With very little name space, give the HUD shortcut's subtitle and its conflict their own
        // lines. Keep the two-line layout wherever the same words fit side by side.
        var stacked = a.Subtitle is { } noteText && clashing &&
            d.Measure(noteText, GameTextStyle.UiSecondary, 16).W + d.U(16) +
            d.Measure(shared.Count == 1 ? TextOf(shared[0]).OwnerAndName : rowText.SharedLine,
                GameTextStyle.UiSecondary, 16).W > nameRoom;
        var wrapTitle = clashing && a.Subtitle != null && d.Measure(a.Name, GameTextStyle.UiBody, 23).W > nameRoom;
        var titleSize = wrapTitle ? 18 : 23;
        var titleLines = wrapTitle ? Math.Min(2, d.Wrap(a.Name, GameTextStyle.UiBody, titleSize, nameRoom).Length) : 1;
        var noteStep = d.U(22 * PageSettings.Grow(d.T));
        if (stacked) h += noteStep;
        if (titleLines > 1) h += d.U(titleSize * 1.3f * PageSettings.Grow(d.T));
        var visible = y + h > view0 && y < view1;
        var cellH = d.U(CellUnits);
        var cy0 = MathF.Round(y + (h - cellH - (count - 1) * step) / 2);
        var pulse = visible && clashing ? EmberPulse(d.Ctx.NowMs, d.T.ReducedMotion) : 0f;
        if (visible && clashing)
        {
            d.Rect(x0, y, x1, y + h, d.C(UiToken.Ember, 0.11f + 0.15f * pulse));
            d.Rect(x0, y, x0 + d.U(3), y + h, d.C(UiToken.Ember, 0.72f + 0.28f * pulse));
        }
        var focused = false;
        if (first) _onCell = false;
        for (var i = 0; i < count; ++i)
        {
            var top = cy0 + i * step;
            if (i < keys)
                focused |= Cell(d, a, KeyDevice.Keyboard, i, key0, top, key1, top + cellH, visible, first && i == 0, clashing, pulse);
            if (i < pads)
                focused |= Cell(d, a, KeyDevice.Controller, i, ctrl0, top, ctrl1, top + cellH, visible, false, clashing, pulse);
        }
        // ImGui scrolls to the cap, which is shorter than this row. Include the title and the conflict on arrival.
        if (a.Subtitle is not null)
        {
            if (focused && !_subtitleFocused && (stacked || wrapTitle) && h <= view1 - view0)
            {
                var delta = y < view0 ? y - view0 : Math.Max(0, y + h - view1);
                if (delta != 0) d.Kit.ScrollTo(d.Ui.Cursor.ScrollY + delta);
            }
            _subtitleFocused = focused;
        }
        _onCell |= focused;
        if (!visible) return y + h;
        d.Rule(x0, x1, y + h - d.U(1), UiToken.Rule, 0.6f);
        if (clashing) d.Rect(x0, y, x1, y + h, d.C(UiToken.Ember, 0.28f + 0.36f * pulse), Math.Max(1, d.U(1)));
        // One mouse target for the name and its second line. Leave the keyboard/controller
        // navigation grid and the two binding columns alone. Never arm a capture here.
        if (!d.Ctx.NavVisible && !d.Ctx.ModalUp && !Capture.Armed && !UiEngine.CaptureJustEnded(BoxId) &&
            d.Hit(rowText.InspectHit, x0, y, key0 - d.U(6), y + h).Clicked)
            _inspectClick = a.Id;
        var (_, nh) = d.Measure(a.Name, GameTextStyle.UiBody, 23);
        var cy = y + h / 2;
        var ink = a.Enabled ? UiToken.Ink : UiToken.Muted;
        var ny = twoLines ? cy - nh + d.U(2) : cy - nh / 2;
        var sx = x0 + d.U(26);
        var sy = cy + d.U(4);
        bool nameWhole;
        if (a.Subtitle is { } subtitle)
        {
            var titleStep = d.U(titleSize * 1.3f * PageSettings.Grow(d.T));
            if (stacked) sy -= noteStep / 2;
            if (titleLines > 1) sy += titleStep / 2;
            if (stacked || wrapTitle) ny = sy - titleLines * titleStep;
            if (wrapTitle)
            {
                d.Paragraph(nx, ny, nameRoom, a.Name, GameTextStyle.UiBody, titleSize, ink,
                    maxLines: 2, lineGap: 1.3f * PageSettings.Grow(d.T));
                nameWhole = d.Wrap(a.Name, GameTextStyle.UiBody, titleSize, nameRoom).Length <= 2;
            }
            else
            {
                var title = d.Fit(a.Name, GameTextStyle.UiBody, titleSize, nameRoom);
                d.Text(nx, ny, title, GameTextStyle.UiBody, titleSize, ink);
                nameWhole = title == a.Name;
            }
            var noteSize = clashing ? TextFit.SizeFor(d.Measure(subtitle, GameTextStyle.UiSecondary, 16).W, nameRoom, 16, 14) : 16;
            var note = d.Fit(subtitle, GameTextStyle.UiSecondary, noteSize, nameRoom);
            d.Text(nx, sy, note, GameTextStyle.UiSecondary, noteSize, UiToken.Muted);
            nameWhole &= note == subtitle;
            sx = stacked ? nx : nx + d.Measure(note, GameTextStyle.UiSecondary, noteSize).W + d.U(16);
            if (stacked) sy += noteStep;
        }
        else nameWhole = NameAndContext(d, a, nx, ny, nameRoom, GameTextStyle.UiBody, 23, ink);
        var sharedLine = rowText.SharedLine;
        var shownShared = sharedLine;
        if (sharedLine.Length > 0)
        {
            var (_, sh) = d.Measure("A", GameTextStyle.UiSecondary, 16);
            var sharedRoom = Math.Max(0, key0 - d.U(12) - sx);
            if (a.Subtitle != null)
            {
                if (!stacked) d.Text(sx - d.U(11), sy, "·", GameTextStyle.UiSecondary, 16, UiToken.Muted);
                if (shared.Count == 1 && d.Measure(sharedLine, GameTextStyle.UiSecondary, 16).W > sharedRoom)
                    sharedLine = TextOf(shared[0]).OwnerAndName;
            }
            else if (clashing) DiamondOutline(d, x0 + d.U(17), sy + sh / 2, d.U(9), d.C(UiToken.Ember, 0.80f + 0.20f * pulse));
            shownShared = d.Fit(sharedLine, GameTextStyle.UiSecondary, 16, sharedRoom);
            d.Text(sx, sy, shownShared, GameTextStyle.UiSecondary, 16, clashing ? UiToken.Ember : UiToken.Muted);
        }
        // a name or second line cut short shows whole while the pointer is on its row, or one of its cells has the focus
        var hoverY = d.Ui.Pointer is { } pt && pt.X >= x0 && pt.X < key0 && pt.Y >= y && pt.Y < y + h ? pt.Y : float.NaN;
        var rowHover = !float.IsNaN(hoverY);
        var rowFocus = focused && d.Ctx.NavVisible;
        if (rowHover || rowFocus)
        {
            if (!nameWhole && (shownShared == sharedLine || !rowHover || hoverY < cy))
                d.Tip(nx, ny, rowText.Named, x1);
            else if (sharedLine.Length > 0 && shownShared != sharedLine)
                d.Tip(sx, sy, sharedLine, x1);
        }
        return y + h;
    }

    // An action's name and, muted beside it, when it works (KeyBinding.ContextLabel). Where they do not both fit the name is cut
    // and the label stays, but it takes no more than half the room from a name that needs it; where that leaves it only a few
    // letters (a large Kiln size) the name keeps the room and the label waits for the row's tip. True when both are whole.
    private static bool NameAndContext(SystemDraw d, KeyAction a, float x, float y, float room, GameTextStyle style, float size, UiToken ink)
    {
        string? context = null;
        if (a.ContextLabel is { } whole)
        {
            var both = Math.Max(0, room - d.U(10));
            var most = Math.Max(both / 2, both - d.Measure(a.Name, style, size).W);
            context = d.Fit(whole, GameTextStyle.UiSecondary, 17, most);
            if (context != whole && most < d.U(110) * PageSettings.Grow(d.T)) context = null;
            else room = Math.Max(0, both - d.Measure(context, GameTextStyle.UiSecondary, 17).W);
        }
        var name = d.Fit(a.Name, style, size, room);
        d.Text(x, y, name, style, size, ink);
        if (context is null) return name == a.Name && a.ContextLabel is null;
        var (nw, nh) = d.Measure(name, style, size);
        var lh = d.Measure(context, GameTextStyle.UiSecondary, 17).H;
        d.Text(x + nw + d.U(10), y + (nh - lh) / 2, context, GameTextStyle.UiSecondary, 17, UiToken.Muted);
        return name == a.Name && context == a.ContextLabel;
    }

    private static void DiamondOutline(SystemDraw d, float cx, float cy, float size, Color c)
    {
        d.Diamond(cx, cy, size, c);
        d.Diamond(cx, cy, size - d.U(3), d.C(UiToken.Panel));
    }

    // One binding cell (style.css .binding): the key cap or the controller glyph, "Unbound", or "Listening…" while it waits.
    private bool Cell(SystemDraw d, KeyAction a, KeyDevice device, int index, float x0, float y0, float x1, float y1, bool visible, bool first,
        bool clashing, float pulse)
    {
        var text = TextOf(a).At(device, index);
        var keyboard = device == KeyDevice.Keyboard;
        var key = text.Focus;
        var accepts = a.Accepts(device);
        var selectable = accepts || (keyboard && (a.Emf is not null || a.External));  // inspect a locked setting to learn why
        var focusNew = _focusListening && Capture.Armed && Capture.Id == a.Id && Capture.Device == device && Capture.Index == index;
        if (focusNew) _focusListening = false;
        var focusNow = focusNew || _pendingFocus == key || d.Ctx.WantsFocus(key) || (_restoreCell && _captureCell == key) ||
                       (first && keyboard && d.Ctx.WantsDefaultFocus());
        if (_pendingFocus == key) _pendingFocus = null;
        if (_restoreCell && _captureCell == key && !Capture.Armed) _restoreCell = false;
        var (clicked, item) = d.Hit(text.Hit, x0, y0, x1, y1, focusNow, !selectable);
        if (item.Focused || (clicked && selectable && !d.Ctx.ModalUp))
        {
            d.Ctx.Focused(key);
            // the player is on a cell of the list: the panel follows it (a row's change no longer brings the old action back)
            _from = null;
            _held = null;
            _index = index;
            _column = device;  // the side panel's Unbind is this column's
            if (_selected != a.Id)
            {
                _selected = a.Id;
                if (_confirmGroup is not null && GroupOf(a.Id)?.Name != _confirmGroup) _confirmGroup = null;
                UiGameLook.PlaySound(UiSound.Focus);
            }
        }
        // a controller's Right (the D-pad, or the left stick) on the row's rightmost cell goes to the side panel's buttons; the
        // D-pad's is claimed every frame the cell has the focus, so ImGui's navigation never moves on it (a press while listening
        // is the capture's: kept from ImGui); the stick cannot be claimed, but ImGui finds nothing level to move to there
        // Where the panel lists clash rows, Right goes to the first of them (the keyboard's arrow too: ImGui's own move would
        // pick whichever row happens to be level), and Down from the rows reaches the buttons.
        if (item.Focused && !Capture.Armed && KeysModel.RightGoesToPanel(a, device, index))
        {
            var pad = d.Ui.KeyPressed(UiKey.GamepadDpadRight, claim: true) | _stick > 0;
            if (!_panelHasRows) _toButtons |= pad;
            else if (pad | d.Ui.KeyPressed(UiKey.Right, claim: true)) _toRows = true;
        }
        var listening = Capture.Armed && Capture.Id == a.Id && Capture.Device == device && Capture.Index == index;
        // a refused Enter, Space or A reaches ImGui's navigation too, which activates the listening cell: not the player's
        // click that stops listening (the capture keeps waiting for the other device's press, as the inspector says)
        if (clicked && accepts && !d.Ctx.ModalUp && !UiEngine.CaptureJustEnded(BoxId) && !(listening && Capture.RefusedJustNow))
        {
            var now = ClockForTests?.Invoke() ?? Environment.TickCount64;
            if (listening)
            {
                _selected = a.Id;
                // the new second cell goes, and the rows under it move up
                if (SecondCell(a, device)) (_cellGoneAt, _cellGoneDevice, _cellGoneTop, _cellGoneBottom) = (now, device, y0, y1);
                StopCapture();
            }
            else if (d.Ctx.NavVisible || now - _cellGoneAt >= DoubleClickMs || device != _cellGoneDevice || y0 >= _cellGoneBottom || y1 <= _cellGoneTop)
            {
                _selected = a.Id;
                StartCapture(a, device, index);
            }
        }
        if (!visible) return item.Focused;
        var hovered = item.Hovered && selectable;
        var k = a.On(device, index);
        var clashingCell = clashing && selectable && !k.IsNone && !listening && text.Shared.Count > 0;
        d.Rect(x0, y0, x1, y1, d.C(hovered ? UiToken.HoverControl : UiToken.Field));
        if (clashingCell) d.Rect(x0, y0, x1, y1, d.C(UiToken.Ember, (hovered ? 0.22f : 0.14f) + 0.18f * pulse));
        if (listening) DashedBox(d, x0, y0, x1, y1, d.C(UiToken.Gold));
        else if (clashingCell) d.Rect(x0, y0, x1, y1, d.C(UiToken.Ember, 0.65f + 0.35f * pulse), Math.Max(1, d.U(1.5f)));
        else d.Rect(x0, y0, x1, y1, d.C(UiToken.FieldEdge), d.U(1));
        if (selectable && !listening && a.Differs(device, index)) Mark(d, x1 - d.U(MarkInset + MarkUnits), y0 + d.U(MarkInset));
        if (item.Focused) d.Focus(x0, y0, x1, y1);
        var cx = (x0 + x1) / 2;
        var cy = (y0 + y1) / 2;
        if (listening)
        {
            CellWords(d, KilnText.T("keyspage.listening"), cx, cy, x1 - x0 - d.U(12), UiToken.Gold);
            return item.Focused;
        }
        if (!selectable)
        {
            // an EMF mod's key is a keyboard key; the menu opens from the pause menu on a controller
            CellWords(d, KilnText.T(a.KeyboardOnly ? "keyspage.keyboard_only" : "keyspage.pause_menu"),
                cx, cy, x1 - x0 - d.U(12), UiToken.Muted);
            return item.Focused;
        }
        // a text kiln-emf does not read as a key shows as it is
        if (a.Emf is not null && a.Key.IsNone && text.Face.Length > 0 && keyboard) Keycap(d, text.Face, cx, cy, x1 - x0 - d.U(12));
        else KeyFace(d, k, k.IsNone ? "" : text.Face, cx, cy, x1 - x0 - d.U(12), clashingCell, pulse);
        return item.Focused;
    }

    // Kiln's own words in a cell ("Unbound", "Listening…"): a longer translation is smaller, then cut, never over the cell's edge.
    private static void CellWords(SystemDraw d, string words, float cx, float cy, float room, UiToken ink)
    {
        var size = TextFit.SizeFor(d.Measure(words, GameTextStyle.UiControl, 19).W, room, 19, 15);
        var (_, th) = d.Measure(words, GameTextStyle.UiControl, size);
        d.Text(cx, cy - th / 2, d.Fit(words, GameTextStyle.UiControl, size, room), GameTextStyle.UiControl, size, ink, TextAlign.Center);
    }

    // Long stick names can crowd out the actual button, especially at large text sizes.
    // Prefer the translated words, then the short button codes. Keep the trigger at the end.
    private static string PadFace(SystemDraw d, KeyChord key, string words, float room)
    {
        if (d.Measure(words, GameTextStyle.UiControl, 19).W <= room) return words;
        var compact = key.ToString()[PadKeys.Prefix.Length..];
        var split = compact.LastIndexOf('+');
        if (split < 0) return d.Fit(compact, GameTextStyle.UiControl, 19, room);
        var trigger = compact[split..];
        var heldRoom = room - d.Measure(trigger, GameTextStyle.UiControl, 19).W;
        return d.Fit(compact[..split], GameTextStyle.UiControl, 19, heldRoom) + trigger;
    }

    // The face of a key (its words: face): a key cap, a controller glyph, words for a combination, or "Unbound".
    private static void KeyFace(SystemDraw d, KeyChord k, string face, float cx, float cy, float room, bool clashing = false, float pulse = 0f)
    {
        if (k.IsNone)
        {
            CellWords(d, KilnText.T("keyspage.unbound"), cx, cy, room, UiToken.Sub);
            return;
        }
        if (k.IsPad)
        {
            if (KeysModel.Glyph(k) is { } g)
            {
                if (clashing)
                {
                    var gx = cx - d.U(GlyphUnits / 2);
                    var gy = cy - d.U(GlyphUnits / 2);
                    var pad = d.U(3);
                    d.Ui.DrawRect(UiLayer.Window, gx - pad, gy - pad, gx + d.U(GlyphUnits) + pad, gy + d.U(GlyphUnits) + pad,
                        d.C(UiToken.Ember, 0.28f + 0.34f * pulse), d.U(GlyphUnits / 2) + pad);
                }
                if (PadGlyph(d, g, cx - d.U(GlyphUnits / 2), cy - d.U(GlyphUnits / 2), d.U(GlyphUnits))) return;
            }
            face = PadFace(d, k, face, room);
            var (_, th) = d.Measure(face, GameTextStyle.UiControl, 19);
            d.Text(cx, cy - th / 2, face, GameTextStyle.UiControl, 19,
                clashing ? UiToken.Ember : UiToken.Ink, TextAlign.Center);
            return;
        }
        if (clashing)
        {
            var cap = Mix(d.C(UiToken.Keycap), d.C(UiToken.Ember), 0.55f + 0.35f * pulse);
            var shade = Mix(d.C(UiToken.KeycapShade), d.C(UiToken.Ember), 0.70f + 0.25f * pulse);
            Keycap(d, face, cx, cy, room, cap, shade);
        }
        else Keycap(d, face, cx, cy, room);
    }

    /// <summary>A keyboard key cap centred on (cx, cy) (style.css kbd: the cream cap, its darker lower edge); answers its width.</summary>
    internal static float Keycap(SystemDraw d, string cap, float cx, float cy, float room, Color? fill = null, Color? shade = null)
    {
        var text = d.Fit(cap, GameTextStyle.UiKeycap, 0, Math.Max(d.U(20), room - d.U(12)));
        var (tw, th) = d.Measure(text, GameTextStyle.UiKeycap);
        var w = Math.Max(d.U(27), tw + d.U(12));
        float h = d.U(23), x = cx - w / 2, y = cy - h / 2, rad = d.T.Metric(UiMetric.KeycapRadius) * d.S;
        d.Ui.DrawRect(UiLayer.Window, x, y, x + w, y + h, shade ?? d.C(UiToken.KeycapShade), rad);
        d.Ui.DrawRect(UiLayer.Window, x, y, x + w, y + h - d.U(2), fill ?? d.C(UiToken.Keycap), rad);
        d.Text(x + (w - tw) / 2, y + (h - d.U(2) - th) / 2, text, GameTextStyle.UiKeycap);
        return w;
    }

    /// <summary>A controller button's glyph from the game's input art for the family in use; false when it is not there.</summary>
    internal static bool PadGlyph(SystemDraw d, UiHintAction a, float x, float y, float size)
    {
        var field = a switch
        {
            UiHintAction.Confirm => "faceBottom",
            UiHintAction.Back => "faceRight",
            UiHintAction.Alt => "faceLeft",
            UiHintAction.Search => "faceTop",
            UiHintAction.Previous => "shoulderLeftUpper",
            UiHintAction.Next => "shoulderRightUpper",
            UiHintAction.LeftTrigger => "shoulderLeftLower",
            UiHintAction.RightTrigger => "shoulderRightLower",
            _ => null,
        };
        return field is not null &&
               d.Icon("inputAssets.gamepadButtons." + KilnShell.GlyphField(UiWidgets.Input.Glyphs) + "." + field, x, y, size, Color.White);
    }

    private static void DashedBox(SystemDraw d, float x0, float y0, float x1, float y1, Color c)
    {
        var t = Math.Max(1, d.U(1));
        float dash = d.U(4), gap = d.U(3);
        for (var x = x0; x < x1; x += dash + gap)
        {
            var e = Math.Min(x + dash, x1);
            d.Rect(x, y0, e, y0 + t, c);
            d.Rect(x, y1 - t, e, y1, c);
        }
        for (var y = y0; y < y1; y += dash + gap)
        {
            var e = Math.Min(y + dash, y1);
            d.Rect(x0, y, x0 + t, e, c);
            d.Rect(x1 - t, y, x1, e, c);
        }
    }

    // ---- the inspector ----

    private void DrawInfo(SystemDraw d, PageRect r)
    {
        var ui = d.Ui;
        _onButtons = false;
        _onRowName = _onRowCap = false;
        ui.PlaceNextWidget(r.X, r.Y, r.Right, r.Bottom);
        if (!ui.BeginGamePanel("##kiln.keys.info", UiPanelStyle.Framed)) return;
        try
        {
            InfoBody(d, r);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    private const GameTextStyle HelpStyle = GameTextStyle.UiBody;
    private const float HelpSize = 20f, HelpLineGap = 1.3f, HelpGap = 10f;

    private static float ParagraphHeight(SystemDraw d, int lines, GameTextStyle style, float size, float lineGap)
    {
        if (lines <= 0) return 0;
        var h = d.Line(style, size);
        var step = (size > 0 ? d.U(size) : h) * lineGap;
        return (lines - 1) * step + h;
    }

    private List<(KeyAction Action, KeyChord Key)> ClashRows(KeyAction? focus)
    {
        var rows = new List<(KeyAction Action, KeyChord Key)>();
        if (focus is { } one)
        {
            foreach (var column in (ReadOnlySpan<KeyDevice>)[KeyDevice.Keyboard, KeyDevice.Controller])
            {
                for (var i = 0; i < one.Count(column); ++i)
                {
                    if (TextOf(one).At(column, i).Shared is not { Count: > 0 } shared) continue;
                    var key = one.On(column, i);
                    if (rows.Contains((one, key))) continue;
                    var clash = KeysModel.ClashKey(one, key);
                    rows.Add((one, key));
                    foreach (var x in shared) rows.Add((x, KeysModel.KeyOf(x, clash, one.AnyModifiers)));
                }
            }
        }
        else
            foreach (var (k, list) in _clashes)
                foreach (var x in list)
                {
                    var key = KeysModel.KeyOf(x, k);
                    if (KeysModel.ClashKey(x, key) == k) rows.Add((x, key));
                }
        return rows;
    }

    // The rows the side panel lists for an action (null: every clash) and, while it stays on the one a row was changed from,
    // what the changed row's new key clashes with.
    private List<(KeyAction Action, KeyChord Key)> PanelRows(KeyAction? shown)
    {
        var rows = ClashRows(shown);
        if (_changed is not { } c || shown is null || shown.Id != c.Shown || Find(c.Row) is not { } row ||
            c.Slot >= row.Count(c.Column) || TextOf(row).At(c.Column, c.Slot).Shared is not { Count: > 0 } shared) return rows;
        var key = row.On(c.Column, c.Slot);
        var clash = KeysModel.ClashKey(row, key);
        Add(row, key);
        foreach (var x in shared) Add(x, KeysModel.KeyOf(x, clash, row.AnyModifiers));
        return rows;

        void Add(KeyAction x, KeyChord k)
        {
            if (!rows.Any(r => r.Action.Id == x.Id && r.Key == k)) rows.Add((x, k));
        }
    }

    // One clash row as two controls: the cell of the list its key is in, the name's id (null for the action the panel shows:
    // the player is there) and the key cap's (null where the key can't be changed: a locked setting of another loader).
    private readonly record struct ClashRow(KeyAction Action, KeyChord Key, KeyDevice Column, int Slot, CellText Text, string? Name,
        string? Cap, ClashLayout Layout = default);

    private List<ClashRow> Controls(List<(KeyAction Action, KeyChord Key)> rows, string? shown)
    {
        var controls = new List<ClashRow>(rows.Count);
        foreach (var (a, k) in rows)
        {
            var column = k.IsPad ? KeyDevice.Controller : KeyDevice.Keyboard;
            var slot = 0;
            for (var i = 0; i < a.Count(column); i++)
                if (a.On(column, i) == k)
                {
                    slot = i;
                    break;
                }
            var text = TextOf(a).At(column, slot);
            // one row for one cell: two controls of one id would be one to ImGui
            if (controls.Any(x => x.Action.Id == a.Id && x.Column == column && x.Slot == slot)) continue;
            controls.Add(new(a, k, column, slot, text, a.Id == shown ? null : text.ClashName, a.Accepts(column) ? text.ClashCap : null));
        }
        return controls;
    }

    private static string? FirstControl(List<ClashRow> rows)
    {
        foreach (var t in rows)
            if ((t.Name ?? t.Cap) is { } first) return first;
        return null;
    }

    // The conflicts section's caption with its gaps, and one of its rows' height (UI units).
    private static float ConflictsHead(SystemDraw d) => d.U(16 + 10) + d.Line(GameTextStyle.UiCaption, 16);
    private const int ClashRowUnits = 42;

    // A narrow side panel (a large Kiln size or text scale), where one line would cut a clash row's names to a few letters;
    // a row there with its owner over its action; and the room a panel keeps for its first row
    private static bool NarrowPanel(SystemDraw d, float width) => width < d.U(320) * PageSettings.Grow(d.T);
    private static float StackedRow(SystemDraw d) =>
        d.Line(GameTextStyle.UiSecondary, 16) + d.Line(GameTextStyle.UiControl, 22) + d.U(4);
    private static float FirstRow(SystemDraw d, float width) => NarrowPanel(d, width) ? StackedRow(d) : d.U(ClashRowUnits);

    // How many wrapped lines of optional help fit without pushing device guidance, raw ID, conflicts or the foot (its buttons
    // and the owner's reset question: bottomRoom is above them) out of the space they already occupy.
    private static int HelpLines(SystemDraw d, float width, float y, float bottomRoom, float reserve, string? rawId, float rawH,
        string? how, int clashRows)
    {
        if (width <= 0) return 0;
        var afterY = y;
        var howGap = 0f;
        var howShown = 0;
        if (how is not null)
        {
            var howMax = Math.Min(2, d.LinesIn(bottomRoom - reserve - afterY, GameTextStyle.UiSecondary, 19, 1.3f));
            howShown = Math.Min(howMax, d.Wrap(how, GameTextStyle.UiSecondary, 19, width).Length);
            howGap = ParagraphHeight(d, howShown, GameTextStyle.UiSecondary, 19, 1.3f) + d.U(8);
            afterY += howGap;
        }
        var sectionGap = d.U(SystemDraw.InfoSectionGap);
        afterY += sectionGap;
        var rawSection = rawId is not null ? rawH + d.U(8) : 0f;
        var rawFitsWithoutHelp = rawId is not null && afterY + rawH <= bottomRoom;
        if (rawId is not null) afterY += rawSection;

        var dividerH = ConflictsHead(d);
        var clashRowH = clashRows > 0 ? FirstRow(d, width) : d.U(ClashRowUnits);
        // Optional help must leave the first control even when the pad instructions would consume
        // that space. The instructions themselves take only the lines left above the clash list.
        var conflictsNeeded = clashRows > 0 ? dividerH + clashRowH : 0f;
        if (afterY + dividerH + clashRowH <= bottomRoom)
        {
            if (clashRows == 0)
            {
                conflictsNeeded = dividerH + clashRowH;
            }
            else
            {
                var cy = afterY + dividerH;
                var visible = 0;
                while (visible < clashRows && cy + clashRowH <= bottomRoom)
                {
                    cy += clashRowH;
                    visible++;
                }
                conflictsNeeded = dividerH + Math.Max(1, visible) * clashRowH;
            }
        }
        var maxAfterHelp = bottomRoom - howGap - sectionGap - rawSection - conflictsNeeded;
        if (rawFitsWithoutHelp) maxAfterHelp = Math.Min(maxAfterHelp, bottomRoom - howGap - sectionGap - rawH);
        if (howShown > 0)
            maxAfterHelp = Math.Min(maxAfterHelp, bottomRoom - reserve - ParagraphHeight(d, howShown, GameTextStyle.UiSecondary, 19, 1.3f));
        var grow = PageSettings.Grow(d.T);
        var helpLineGap = HelpLineGap * grow;
        var helpTail = (grow - 1f) * d.Line(HelpStyle, HelpSize);
        var avail = maxAfterHelp - y - d.U(HelpGap) - helpTail - 0.5f;
        return d.LinesIn(avail, HelpStyle, HelpSize, helpLineGap);
    }

    private void InfoBody(SystemDraw d, PageRect r)
    {
        float x0 = r.X + d.U(35), x1 = r.Right - d.U(35);
        var width = x1 - x0;
        var a = Find(_selected);
        var listening = Capture.Armed ? Find(Capture.Id) : null;
        // the question is read once for the frame (the window thread may ask another meanwhile): what the panel says, its
        // buttons and what they answer are about the same one. Read here with the capture, not taken from TickAsked: a capture
        // the window thread ended since shows its question now (checked and focused on the next frame), never the plain
        // buttons for a frame with Unbind where Cancel stood. Only under its own action (a click on a name this frame chose
        // another, whose name heads the panel).
        var asked = listening is null && _asked is { } q && a?.Id == q.Action.Id ? q : null;
        string heading, text;
        if (listening is not null)
        {
            heading = KilnText.T("keyspage.info.rebind");
            text = KilnText.T(listening.ClickModifier ? "keyspage.info.press_modifier" : Capture.Device == KeyDevice.Keyboard ? "keyspage.info.press_key" : "keyspage.info.press_pad", ("action", listening.PromptName));
        }
        else if (a is not null)
        {
            heading = a.Name;
            // a new second key's cell (past the column's slots) has no default
            var defaultKey = a.OneKey ? a.Default : a.Slot(_column, _index)?.Default ?? (_index < a.Count(_column) ? a.Default : KeyChord.None);
            var def = a.Emf is { } row ? EmfKeys.Show(row.Default)
                : defaultKey.IsNone ? KilnText.T("keyspage.unbound") : defaultKey.IsPad ? KeysModel.PadWords(defaultKey) : KeyLayout.Show(defaultKey);
            text = a.External ? KilnText.T("keyspage.window.info")
                : KilnText.T(a.Menu ? "keyspage.info.menu_line" : a.Emf is not null ? "keyspage.info.emf_line" : "keyspage.info.line", ("owner", a.Group), ("default", def));
        }
        else
        {
            heading = KilnText.T("keyspage.info.shared");
            text = KilnText.T("keyspage.info.shared_text");
        }
        // the row changed last is listed on only while the panel stays with the action it was changed from
        if (_changed is { } changed && _from is null && listening is null && asked is null && a?.Id != changed.Shown) _changed = null;
        // the clashes: of the action shown (while a row's cap listens, of the one the panel showed; while a new key is asked
        // about, who uses it already), or all of them; the row of the action the panel shows has no name to press
        var listed = _from is { } from ? Find(from.Shown) : listening ?? a;
        var rows = Controls(asked is not null ? UsedByNew(asked) : PanelRows(listed), asked?.Action.Id ?? listed?.Id);
        var caption = KilnText.T("keyspage.info.caption");
        var buttons = InfoButtons(a, listening, asked);
        // a row's capture keeps the panel on another action: no second key from there
        if (_from is not null && listening is not null) buttons = buttons.Where(b => b != KeysButton.AddKey).ToArray();
        var rawId = _raw ? (listening ?? a)?.Id : null;
        var rawH = d.Measure("A", GameTextStyle.UiSecondary, 17).H;
        var ask = Ask(d, r, listening, asked);
        // "Add a second key" is one button more than before 1.0, and the clash rows are controls: where the full buttons
        // would push the raw ID or the conflicts' first line off the panel, they are the compact ones
        var keep = buttons.Contains(KeysButton.AddKey) || (rows.Count > 0 && ask.Lines == 0)
            ? d.U(12 + SystemDraw.InfoSectionGap) + (rawId is null ? 0 : rawH + d.U(8)) + ConflictsHead(d) +
              (rows.Count > 0 ? FirstRow(d, width) : d.U(ClashRowUnits))
            : 0;
        var reserve = rawId is null ? 0 : d.U(12 + SystemDraw.InfoSectionGap) + rawH;  // the raw ID's line, when it is asked for
        var subtitle = listening is null ? a?.Subtitle : null;
        var subtitleHeight = subtitle == null ? 0 : d.Measure(subtitle, GameTextStyle.UiSecondary, 19).H + d.U(5);
        var foot = FootOf(d, r, caption, heading, buttons.Count, ask, keep + subtitleHeight, reserve);
        // Only a clash can force a different heading below. Otherwise draw it once in the usual order.
        var top = rows.Count == 0 ? d.InfoTop(r, InfoIcon, foot.Caption ? caption : null, heading, foot.Motif)
            : d.InfoBodyTop(r, foot.Caption ? caption : null, heading, foot.Motif);
        var y = top + subtitleHeight;
        // what the inspector says stays over its foot (the buttons, and the question over them: a new key's or the owner's
        // reset; a large Kiln size or text scale, a long translation): each paragraph takes the lines that fit above it (cut
        // with "…") and the room the raw ID's line needs when it is asked for, the clashes only the room left
        var bottomRoom = d.FootBottom(r) - buttons.Count * foot.Step - foot.AskHeight;
        if (foot.AskLines > 0) bottomRoom -= d.U(12);  // a question stands apart from what is over it, as over its answers
        // room kept under the text for the first clash row (the rows are controls): not while a list cell listens, and never
        // at the cost of the first line of what the panel says
        var rowsRoom = rows.Count > 0 && (listening is null || _from is not null)
            ? d.U(SystemDraw.InfoSectionGap) + ConflictsHead(d) + FirstRow(d, width) : 0;
        int FitLines(int most, GameTextStyle style, float size, float gap) =>
            Math.Min(most, d.LinesIn(bottomRoom - rowsRoom - reserve - y, style, size, gap));
        // why the last press was refused, while the page listens (read once: the window thread's presses set it)
        var refused = listening is not null && Capture.Refusal is { } key ? KilnText.T(key) : null;
        // The paragraph adds 12 units after its last line. Even one line must leave the first control whole.
        var textLines = rowsRoom > 0
            ? Math.Min(4, d.LinesIn(bottomRoom - rowsRoom - reserve - y - d.U(12), GameTextStyle.UiBody, 24, 1.36f))
            : FitLines(4, GameTextStyle.UiBody, 24, 1.36f);
        // At the largest Kiln size and text scale the panel's buttons can leave no room for a line of text, the caption and a
        // row together. The rows are controls, so there the text, the help and both captions give way (a row says whose action
        // it is, a listening one says so), and the other actions' rows come first; never why a press was refused
        var tight = textLines < 1 && rowsRoom > 0 && refused is null;
        if (textLines < 1 && rowsRoom > 0 && !tight) textLines = Math.Min(1, d.LinesIn(bottomRoom - reserve - y, GameTextStyle.UiBody, 24, 1.36f));
        if (tight)
        {
            foot = foot with { Caption = false, Motif = false };
            // Five actions can leave less than a single row under a two-line heading. Keep the heading to one
            // line there, leaving the full name in the list and its tip.
            if (subtitle == null && d.InfoBodyTop(r, null, heading, false) + reserve + d.U(8) + FirstRow(d, width) > bottomRoom)
                heading = d.Fit(heading, GameTextStyle.UiWindowTitle, 43, width);
            rows = [.. rows.OrderBy(t => t.Name is null)];
        }
        if (rows.Count == 0) y = top;
        else if (tight && subtitle is not null)
        {
            // The HUD shortcut also has a second line. Fit its heading to one line above it.
            var size = TextFit.SizeFor(d.Measure(heading, GameTextStyle.UiWindowTitle, 43).W, width, 43, 18);
            y = r.Y + d.U(30);
            d.Text(x0, y, d.Fit(heading, GameTextStyle.UiWindowTitle, size, width), GameTextStyle.UiWindowTitle, size);
            y += d.Measure(heading, GameTextStyle.UiWindowTitle, size).H + d.U(12);
        }
        else y = d.InfoTop(r, InfoIcon, foot.Caption ? caption : null, heading, foot.Motif);
        if (subtitle != null && y + subtitleHeight + reserve <= bottomRoom)
        {
            d.Text(x0, y - d.U(5), d.Fit(subtitle, GameTextStyle.UiSecondary, 19, width), GameTextStyle.UiSecondary, 19, UiToken.Muted);
            y += subtitleHeight;
        }
        if (refused is not null && textLines > 1)
        {
            // it says what to press instead, so it takes the instruction's later lines before it goes without its own (with
            // the listening state's three buttons at the largest sizes there is no room for both whole)
            var room = d.U(12) + ParagraphHeight(d, Math.Min(2, d.Wrap(refused, GameTextStyle.UiSecondary, 19, width).Length),
                GameTextStyle.UiSecondary, 19, 1.3f);
            textLines = Math.Clamp(d.LinesIn(bottomRoom - rowsRoom - reserve - room - y, GameTextStyle.UiBody, 24, 1.36f), 1, textLines);
        }
        if (!tight) y += d.Paragraph(x0, y, width, text, GameTextStyle.UiBody, 24, UiToken.Sub, maxLines: textLines, lineGap: 1.36f) + d.U(12);
        // (while a new key is asked about: how to press that one, and who uses it already)
        var how = tight ? null : asked is not null ? KeysModel.PadHowTo(asked.New)
            : listening is null && a is { Emf: null } ? KeysModel.PadHowTo(a.On(KeyDevice.Controller, _column == KeyDevice.Controller ? _index : 0)) : null;
        // optional binding help (kiln#297): wraps into remaining room above guidance, raw ID, conflicts and buttons, ellipsizes
        // first, and omits itself when there is no room; capture prompts take precedence
        // (when the shortcut works, kiln#332, stands over it by the same rules)
        if (!tight && listening is null && asked is null && a is not null)
        {
            if (a.Subtitle == null && a.ContextLabel is { } context) Optional(context, UiToken.Muted, 2);
            if (a.Help is { } help) Optional(help, UiToken.Ink, int.MaxValue);
        }
        void Optional(string said, UiToken ink, int most)
        {
            var lines = Math.Min(most, HelpLines(d, width, y, bottomRoom, reserve, rawId, rawH, how, rows.Count));
            if (lines <= 0) return;
            var grow = PageSettings.Grow(d.T);
            y += d.Paragraph(x0, y, width, said, HelpStyle, HelpSize, ink, maxLines: lines, lineGap: HelpLineGap * grow) +
                 (grow - 1f) * d.Line(HelpStyle, HelpSize) + d.U(HelpGap);
        }
        // a controller combination is "hold the first, press the last" (Pad:RT+RB fires on RB with RT held, not on RT with RB
        // held: Steam Deck report, 0.2.0-dev.32.38): said for the action shown
        if (how is not null)
        {
            var lines = rowsRoom > 0
                ? Math.Min(2, d.LinesIn(bottomRoom - rowsRoom - reserve - y - d.U(8), GameTextStyle.UiSecondary, 19, 1.3f))
                : FitLines(2, GameTextStyle.UiSecondary, 19, 1.3f);
            if (lines > 0 || rowsRoom == 0)
                y += d.Paragraph(x0, y, width, how, GameTextStyle.UiSecondary, 19, UiToken.Sub, maxLines: lines) + d.U(8);
        }
        // each column keeps its own key, but a one-key action (the chat log's: kiln.ui's chat router takes one key) gives up
        // the other column's when this one is bound: said before it happens
        var other = (asked?.Device ?? Capture.Device) == KeyDevice.Keyboard ? KeyDevice.Controller : KeyDevice.Keyboard;
        if (!tight && (listening ?? asked?.Action) is { OneKey: true } single && !single.On(other).IsNone)
            y += d.Paragraph(x0, y, width, KilnText.T("keyspage.info.one_key", ("key", TextOf(single).At(other).Face)), GameTextStyle.UiSecondary, 19,
                UiToken.Sub, maxLines: FitLines(2, GameTextStyle.UiSecondary, 19, 1.3f)) + d.U(8);
        if (refused is not null)
        {
            y += d.Paragraph(x0, y, width, refused, GameTextStyle.UiSecondary, 19, UiToken.Warn,
                maxLines: FitLines(2, GameTextStyle.UiSecondary, 19, 1.3f)) + d.U(8);
        }
        // an EMF key that cannot be changed now says why (no world of this player's, a guest), or why the last change was refused
        if (!tight && (listening ?? a)?.Emf is { } em && (em.Locked ?? em.Error ??
            (em.Definition?.RequiresRestart == true ? KilnText.T("settingspage.applies_next") : null)) is { } emWhy)
            y += d.Paragraph(x0, y, width, emWhy, GameTextStyle.UiSecondary, 19, UiToken.Warn, maxLines: FitLines(2, GameTextStyle.UiSecondary, 19, 1.3f)) + d.U(8);
        y += d.U(tight ? 8 : SystemDraw.InfoSectionGap);
        if (rawId is not null)
        {
            if (y + rawH <= bottomRoom) d.Text(x0, y, "# " + rawId, GameTextStyle.UiSecondary, 17, UiToken.Muted);
            y += rawH + d.U(8);
        }
        // the clashes (their caption only where a line of them fits under it)
        var fromButton = _upToRows;
        _upToRows = false;
        _panelHasRows = false;
        if (y + (tight ? 0 : ConflictsHead(d)) + d.U(ClashRowUnits) > bottomRoom)
        {
            _toButtons |= _toRows;
            _pendingRow = null;
            DrawButtons(d, r, x0, a, listening, asked, buttons, foot);
            return;
        }
        if (!tight) y = d.Divider(x0, x1, y, KilnText.T("keyspage.info.conflict"));
        if (rows.Count == 0)
        {
            var none = KilnText.T("keyspage.no_clash");
            d.Badge(x0 + d.BadgeWidth(none), y + d.U(22), none, UiTone.Ok);
        }
        var first = FirstControl(rows);
        _panelHasRows = first is not null;
        if (_toRows)
        {
            if (first is not null) _pendingRow = first;
            else _toButtons = true;
        }
        // ImGui cannot always move up into a scrolled child from its parent's first button. Submit
        // the button first so the request for the last available control in the child survives.
        var last = rows.FindLast(t => t.Cap != null || t.Name != null);
        var returning = fromButton && first is not null && !Capture.Armed;
        if (returning)
        {
            DrawButtons(d, r, x0, a, listening, asked, buttons, foot);
            _pendingRow = last.Cap ?? last.Name;
        }
        var left = false;
        var press = ClashList(d, rows, x0, x1, y, bottomRoom, listed?.Id, ref left);
        _pendingRow = null;
        // Cross the same boundary in the other direction. A d-pad move can otherwise stop at the child edge.
        if (!returning && buttons.Count > 0 && !Capture.Armed && !d.Ctx.ModalUp &&
            _rowFocused is { } on && (on == last.Cap || on == last.Name))
            _toButtons |= d.Ui.KeyPressed(UiKey.Down, claim: true) | d.Ui.KeyPressed(UiKey.GamepadDpadDown, claim: true);
        if (!returning) DrawButtons(d, r, x0, a, listening, asked, buttons, foot);
        // while a new key is asked about, Left goes to that action's cell, as from the buttons: the question stays
        if (left)
        {
            if ((asked is not null ? a : listed) is { } home) BackToCell(home);
            else _toFilter = true;  // Shared bindings, before a cell was selected (even an empty filtered list)
        }
        if (press is { } pressed) Press(d.Ctx, pressed);
    }

    // The side panel's foot: each button's step (its height and the gap under it), whether the buttons are the compact ones,
    // whether the inspector keeps its motif and its caption over the heading, and the question over the buttons (a new key's,
    // or the owner's reset: its text, the lines of it shown and their height; none when nothing is asked).
    private readonly record struct Foot(float Step, float Gap, bool Compact, bool Motif, bool Caption, string Ask, int AskLines, float AskHeight);

    // The question over the two answers, and how many lines it wraps to across the panel's text: a new key's ("Change F9 to
    // K?") over Keep and Confirm, or the owner's reset ("Put every key of … back to its default?") over Keep and Reset; none
    // while the page listens or when nothing is asked.
    private (string Text, int Lines) Ask(SystemDraw d, PageRect r, KeyAction? listening, KeyChange? asked)
    {
        var text = asked is not null ? Question(asked)
            : listening is null && _confirmGroup is { } group ? KilnText.T("keyspage.reset_group_ask", ("owner", group)) : null;
        if (text is null) return ("", 0);
        return (text, d.Wrap(text, GameTextStyle.UiBody, 22, r.Width - d.U(2 * 35)).Length);
    }

    // At a large Kiln size and text scale four buttons (Reset to default, Unbind, the owner's Reset, Show raw ID) ran over
    // the heading, and a question over its two answers ran over it too. The player must read which action a new key's question
    // is about, so the head keeps its heading and leaves out its motif first. The foot (the question and the buttons; with
    // no question, a line of the body's text kept over them: what to press, while the page listens) keeps the full buttons
    // and the motif where it fits under the heading; else the motif (only a picture) is left out, and the buttons are the
    // compact ones where the full ones still do not fit. The question then keeps the lines that fit (cut with "…").
    // keep: the room to leave under the body's first line besides (the raw ID and the conflicts, with "Add a second key").
    // raw: the room of the raw ID's line, 0 when it is not asked for.
    private static Foot FootOf(SystemDraw d, PageRect r, string caption, string heading, int count, (string Text, int Lines) ask,
        float keep, float raw)
    {
        var (_, th) = d.Measure("A", GameTextStyle.UiBody, 22);
        var askLine = th * 1.3f;  // the question's line (DrawButtons)
        // the heading's last line as drawn at the player's text scale reaches past the kit's line (UiKit.LineHeight is the
        // unscaled one), as the help's tail in InfoBody
        var grow = PageSettings.Grow(d.T);
        var tail = (grow - 1f) * d.Line(GameTextStyle.UiWindowTitle, 43);
        // the body's first line (the action's owner and default, or what to press); the question goes before it
        var bodyLine = ask.Lines > 0 ? 0 : grow * d.Line(GameTextStyle.UiBody, 24);
        var full = new Foot(d.U(d.T.Metric(UiMetric.ButtonHeight) + 15), d.U(15), false, true, true, ask.Text, ask.Lines, ask.Lines * askLine);
        float Top(Foot f) => d.InfoBodyTop(r, f.Caption ? caption : null, heading, f.Motif) + tail + bodyLine + keep;
        // over FootBottom: the buttons (no gap under the last one), and the question with a button's gap under it
        float Height(Foot f) => count * f.Step - f.Gap + (f.AskLines > 0 ? f.Gap + f.AskHeight : 0);
        bool Fits(Foot f) => count == 0 || Top(f) + Height(f) <= d.FootBottom(r);
        if (Fits(full)) return full;
        var plain = full with { Motif = false };
        if (Fits(plain)) return plain;
        var compact = plain with { Step = d.U(UiKit.CompactButtonHeightUnits + 10), Gap = d.U(10), Compact = true };
        if (Fits(compact)) return compact;
        // five buttons at the largest sizes (with no question): the body's line gives way first; where even the compact ones
        // still reach the heading, or leave no room for the raw ID's line the player asked for (it goes before the body's), the
        // caption does too (as the motif, it says nothing of the action), and only where that is not enough either do the
        // buttons stand closer together
        if (ask.Lines == 0)
        {
            bool Clear(Foot f) => Top(f) - keep - bodyLine + Height(f) <= d.FootBottom(r);
            // as InfoBody places it: over the first button's gap
            bool ShowsRaw(Foot f) => d.InfoBodyTop(r, f.Caption ? caption : null, heading, f.Motif) + raw <= d.FootBottom(r) - count * f.Step;
            var bare = compact with { Caption = false };
            if (raw > 0 && !ShowsRaw(compact) && ShowsRaw(bare)) return bare;
            if (Clear(compact)) return compact;
            return Clear(bare) ? bare : bare with { Step = d.U(UiKit.CompactButtonHeightUnits + 5), Gap = d.U(5) };
        }
        var room = d.FootBottom(r) - count * compact.Step - Top(compact);
        var lines = Math.Clamp((int)MathF.Floor(room / askLine), 0, ask.Lines);
        return compact with { AskLines = lines, AskHeight = lines * askLine };
    }

    // Keep the standard control wherever it fits. On a narrow stone lay out the words ourselves, like the stepper's
    // signs, so both lines are centred and the whole stone still handles focus, feedback and activation.
    private static bool PanelButton(SystemDraw d, string label, UiButtonKind kind, bool focus, bool compact, float x, float y,
        float room, float height, bool owner, out string? tip)
    {
        var at = label.IndexOf("##", StringComparison.Ordinal);
        var words = label[..at];
        const GameTextStyle style = GameTextStyle.UiButton;
        var options = new UiWidgetOptions { DefaultFocus = focus, Compact = compact };
        tip = null;
        if (d.Measure(words, style).W <= room - d.U(2 * UiKit.ButtonPadUnits))
            return d.Ui.ActionButton(label, kind, options);

        tip = words;
        var pressed = d.Ui.ActionButton(label[at..], kind, options with { Width = room / d.S });
        var b = d.Ui.LastWidget;
        var cx = b.Width > 0 ? (b.MinX + b.MaxX) / 2 : x + room / 2;
        var cy = b.Height > 0 ? (b.MinY + b.MaxY) / 2 : y + height / 2;
        var ink = kind == UiButtonKind.Primary ? UiToken.ButtonLabel : UiToken.Ink;
        var (lines, size, line) = ButtonLines(d, words, room - d.U(16), height - d.U(2), owner);
        var top = cy - lines.Length * line / 2;
        foreach (var l in lines)
        {
            d.Text(cx, top, l, style, size, ink, TextAlign.Center);
            top += line;
        }
        return pressed;
    }

    private static (string[] Lines, float Size, float Step) ButtonLines(SystemDraw d, string words, float width, float height, bool owner)
    {
        const GameTextStyle style = GameTextStyle.UiButton;
        for (var size = 21; size >= 12; size--)
        {
            var lines = d.Wrap(words, style, size, width);
            if (lines.Length > 2 || lines.Any(l => l.EndsWith('…'))) continue;
            var step = d.Measure("Ag", style, size).H;
            if (lines.Length * step <= height) return (lines, size, step);
        }
        // An arbitrary mod name may not fit even on two lines. The tip and question still name the mod.
        if (owner) return ButtonLines(d, KilnText.T("keyspage.reset_group"), width, height, false);
        var small = TextFit.SizeFor(d.Measure(words, style, 12).W, width, 12, 1);
        return ([words], small, d.Measure(words, style, small).H);
    }

    // A press on a clash row's control: the row, on its key cap or its name, and the row's place on the screen.
    private readonly record struct ClashPress(ClashRow Row, bool OnCap, float Top, float Bottom);

    // In a crowded list keep short pairs side by side. Give just the rows that need it a line for the mod,
    // then as many lines as the action and its context need. The same height drives scrolling and both hit boxes.
    private readonly record struct ClashLayout(float Height, float Size, string[]? Owner = null, string[]? Name = null,
        string[]? Context = null, bool StandardStack = false);

    private static ClashLayout MeasureClash(SystemDraw d, KeyAction a, float room, float standard, bool narrow, bool hasSubtitle)
    {
        var (ow, oh) = d.Measure(a.Group, GameTextStyle.UiSecondary, 16);
        var (nw, nh) = d.Measure(a.Name, GameTextStyle.UiControl, 22);
        var cw = a.ContextLabel is { } context ? d.U(10) + d.Measure(context, GameTextStyle.UiSecondary, 17).W : 0;
        if (!narrow)
        {
            if (standard == 0 && ow + d.U(10) + nw + cw <= room) return new(d.U(ClashRowUnits), 22);
            // Preserve the kit's two-line spacing where the unwrapped names already fit.
            if (standard > 0 && ow <= room && nw + cw <= room && oh + nh <= standard)
                return new(standard, 22, StandardStack: true);
        }

        var size = narrow ? TextFit.SizeFor(nw, room, 22, 18) : 22;
        if (size != 22) (nw, nh) = d.Measure(a.Name, GameTextStyle.UiControl, size);
        var owner = d.Wrap(a.Group, GameTextStyle.UiSecondary, 16, room);
        var name = d.Wrap(a.Name, GameTextStyle.UiControl, size, room);
        var height = d.U(narrow && standard == 0 ? 4 : 10) + owner.Length * oh + name.Length * nh;
        // In the narrow inspector the selected HUD action already has its subtitle just above the rows.
        if (hasSubtitle) return new(height, size, owner, name, []);
        if (a.ContextLabel is not { } label || nw + cw <= room) return new(height, size, owner, name);
        var lines = d.Wrap(label, GameTextStyle.UiSecondary, 17, room);
        return new(height + lines.Length * d.Measure(label, GameTextStyle.UiSecondary, 17).H, size, owner, name, lines);
    }

    // If all rows fit stacked, keep the original two-line layout. In a narrow panel the listening word only
    // takes space away from the names while a cap is listening.
    private ClashPress? ClashList(SystemDraw d, List<ClashRow> rows, float x0, float x1, float y, float bottom, string? listed,
        ref bool left)
    {
        var tall = d.Line(GameTextStyle.UiSecondary, 16) + d.Line(GameTextStyle.UiControl, 22) + d.U(10);
        var stack = y + rows.Count * tall <= bottom;
        var narrow = NarrowPanel(d, x1 - x0);
        var caps = rows.Count == 0 ? 0 : CapColumn(d, rows, x1 - x0, !narrow || (_from is not null && Capture.Armed));
        var room = Math.Max(0, x1 - x0 - caps - d.U(8));
        var height = 0f;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var hasSubtitle = narrow && row.Name == null && row.Action.Subtitle != null && !Capture.Armed;
            var layout = MeasureClash(d, row.Action, room, stack ? tall : 0, narrow, hasSubtitle);
            rows[i] = row with { Layout = layout };
            height += layout.Height;
        }
        var pulse = EmberPulse(d.Ctx.NowMs, d.T.ReducedMotion);
        ClashPress? press = null;
        string? focused = null;
        if (y + height <= bottom + 0.5f)
            foreach (var t in rows)
            {
                ClashLine(d, t, x0, x1, y, caps, true, pulse, ref press, ref left, ref focused);
                y += t.Layout.Height;
            }
        else
        {
            var ui = d.Ui;
            var side = d.U(12);  // room for the focus outline of a name, and for the rail on the right
            d.At(x0 - side, y);
            var open = ui.BeginChild("##kiln.keys.clashes", x1 - x0 + side + d.U(16), bottom - y, UiChildFlags.NavFlattened,
                UiWindowFlags.NoScrollbar | UiWindowFlags.NoBackground);
            try
            {
                if (open)
                {
                    var c = ui.Cursor;
                    var ry = c.WindowY - c.ScrollY;  // content space -> screen
                    foreach (var t in rows)
                    {
                        var visible = ry + t.Layout.Height > c.WindowY && ry < c.WindowY + c.WindowHeight;
                        ClashLine(d, t, x0, x1, ry, caps, visible, pulse, ref press, ref left, ref focused);
                        ry += t.Layout.Height;
                    }
                    d.At(x0, ry);
                    ui.Selectable("##kiln.keys.clashes.end", false, 1, 1, UiSelectableFlags.Disabled);
                    var after = ui.Cursor;
                    if (_rowsOf != listed)
                    {
                        _rowsOf = listed;
                        d.Kit.ScrollTo(0);
                    }
                    d.ScrollRail(x1 + d.U(6), y, bottom, after.ScrollY, after.ScrollMaxY);
                }
            }
            finally
            {
                ui.EndChild();
            }
        }
        if (focused != _rowFocused)
        {
            _rowFocused = focused;
            if (focused is not null) UiGameLook.PlaySound(UiSound.Focus);
        }
        return press;
    }

    // The rows' key caps stand in one column, as wide as the widest key of them, and of a capture's word where asked.
    private float CapColumn(SystemDraw d, List<ClashRow> rows, float width, bool word)
    {
        var widest = word ? d.Measure(KilnText.T("keyspage.listening"), GameTextStyle.UiControl, 15).W : 0;
        foreach (var t in rows)
            widest = Math.Max(widest, !t.Key.IsPad ? Math.Max(d.U(27), d.Measure(t.Text.Face, GameTextStyle.UiKeycap).W + d.U(12))
                : KeysModel.Glyph(t.Key) is not null ? d.U(30) : d.Measure(t.Text.Face, GameTextStyle.UiControl, 19).W);
        return Math.Clamp(widest + d.U(16), d.U(56), Math.Max(d.U(56), width * 0.45f));
    }

    // One action of a clash, with its key on the clashing column: two controls. The key cap changes that key here; the name
    // takes the player to the action. A key that can't be changed has a plain cap, the action the panel shows a plain name.
    private void ClashLine(SystemDraw d, in ClashRow t, float x0, float x1, float y, float capWidth,
        bool visible, float pulse, ref ClashPress? press, ref bool left, ref string? focused)
    {
        var a = t.Action;
        var h = t.Layout.Height;
        var cy = y + h / 2;
        var capLeft = x1 - capWidth;
        var boxH = Math.Min(d.U(CellUnits), h - d.U(4));
        float top = cy - boxH / 2, bottom = top + boxH;
        float nameLeft = x0 - d.U(8), nameRight = capLeft - d.U(6), nameTop = y + d.U(1), nameBottom = y + h - d.U(2);
        var listening = _from is not null && Capture.Armed && Capture.Id == a.Id && Capture.Device == t.Column && Capture.Index == t.Slot;
        (bool Clicked, UiItem Item) name = default, cap = default;
        if (t.Name is { } nameId)
        {
            name = d.Hit(nameId, nameLeft, nameTop, nameRight, nameBottom, _pendingRow == nameId);
            if (name.Item.Focused) focused = nameId;
            _onRowName |= name.Item.Focused;
        }
        if (t.Cap is { } capId)
        {
            // as tall as the name's area beside it (the box drawn is smaller): ImGui's Down and Up then keep the column
            cap = d.Hit(capId, capLeft, nameTop, x1, nameBottom, _pendingRow == capId);
            if (cap.Item.Focused) focused = capId;
            _onRowCap |= cap.Item.Focused;
        }
        if ((name.Clicked || cap.Clicked) && !d.Ctx.ModalUp && !UiEngine.CaptureJustEnded(BoxId))
            press = new(t, cap.Clicked, y, y + h);
        // Left on a row's leftmost control goes back to the list (on a cap with a name beside it, Left is ImGui's own step to
        // the name); while a key is captured, Left is the capture's
        var leftmost = t.Name is not null ? name.Item.Focused : cap.Item.Focused;
        if (leftmost && !Capture.Armed &&
            (d.Ui.KeyPressed(UiKey.GamepadDpadLeft, claim: true) | d.Ui.KeyPressed(UiKey.Left, claim: true) | _stick < 0))
            left = true;
        if (!visible) return;
        if (name.Item.Hovered) d.Rect(nameLeft, nameTop, nameRight, nameBottom, d.C(UiToken.Hover));
        if (name.Item.Focused) d.Focus(nameLeft, nameTop, nameRight, nameBottom);
        if (t.Cap is not null)
        {
            d.Rect(capLeft, top, x1, bottom, d.C(cap.Item.Hovered ? UiToken.HoverControl : UiToken.Field));
            if (listening) DashedBox(d, capLeft, top, x1, bottom, d.C(UiToken.Gold));
            else d.Rect(capLeft, top, x1, bottom, d.C(UiToken.FieldEdge), d.U(1));
            if (cap.Item.Focused) d.Focus(capLeft, top, x1, bottom);
        }
        float cx = capLeft + capWidth / 2, faceRoom = capWidth - d.U(8);
        if (listening) CellWords(d, KilnText.T("keyspage.listening"), cx, cy, faceRoom, UiToken.Gold);
        else if (t.Key.IsPad)
        {
            if (!(KeysModel.Glyph(t.Key) is { } g && PadGlyph(d, g, cx - d.U(15), cy - d.U(15), d.U(30))))
            {
                var words = PadFace(d, t.Key, t.Text.Face, faceRoom);
                var (_, wh) = d.Measure(words, GameTextStyle.UiControl, 19);
                d.Text(cx, cy - wh / 2, words, GameTextStyle.UiControl, 19, UiToken.Ink, TextAlign.Center);
            }
        }
        else if (!t.Key.IsNone)
            Keycap(d, t.Text.Face, cx, cy, capWidth,
                Mix(d.C(UiToken.Keycap), d.C(UiToken.Ember), 0.55f + 0.35f * pulse),
                Mix(d.C(UiToken.KeycapShade), d.C(UiToken.Ember), 0.70f + 0.25f * pulse));
        var room = Math.Max(0, capLeft - d.U(8) - x0);
        var cut = !ClashNames(d, a, t.Layout, x0, cy, room);
        // a name cut short shows whole under the pointer or with the focus; a cap that can't be pressed says why
        var onName = name.Item.Focused && d.Ctx.NavVisible;
        var at = d.Ui.Pointer is { } p && p.Y >= y && p.Y < y + h ? p.X : float.NaN;
        if (t.Cap is null && a.Emf?.Locked is { } why && ((at >= capLeft && at < x1) || (onName && !cut)))
            d.Tip(capLeft, y, why, x1);
        else if (cut && (onName || (at >= x0 && at < capLeft))) d.Tip(x0, y, TextOf(a).OwnerAndName, x1);
        d.Rule(x0, x1, y + h - d.U(1), UiToken.Rule, 0.4f);
    }

    private static bool ClashNames(SystemDraw d, KeyAction a, ClashLayout layout, float x, float cy, float room)
    {
        var (ow, oh) = d.Measure(a.Group, GameTextStyle.UiSecondary, 16);
        var nh = d.Measure(a.Name, GameTextStyle.UiControl, layout.Size).H;
        if (layout.Owner is not { } owner || layout.Name is not { } name)
        {
            var ownerY = layout.StandardStack ? cy - layout.Height / 2 + d.U(4) : cy - oh / 2;
            d.Text(x, ownerY, a.Group, GameTextStyle.UiSecondary, 16, UiToken.Gold);
            var offset = layout.StandardStack ? 0 : ow + d.U(10);
            var nameY = layout.StandardStack ? ownerY + d.U(1) + oh : cy - nh / 2;
            return NameAndContext(d, a, x + offset, nameY, room - offset, GameTextStyle.UiControl, layout.Size, UiToken.Sub);
        }
        var ch = layout.Context is null ? 0 : d.Measure(a.ContextLabel, GameTextStyle.UiSecondary, 17).H;
        var top = cy - (owner.Length * oh + name.Length * nh + (layout.Context?.Length ?? 0) * ch) / 2;
        var whole = true;
        Draw(owner, GameTextStyle.UiSecondary, 16, UiToken.Gold, oh);
        if (layout.Context is null && a.ContextLabel != null)
            return NameAndContext(d, a, x, top, room, GameTextStyle.UiControl, layout.Size, UiToken.Sub) && whole;
        Draw(name, GameTextStyle.UiControl, layout.Size, UiToken.Sub, nh);
        if (layout.Context != null) Draw(layout.Context, GameTextStyle.UiSecondary, 17, UiToken.Muted, ch);
        return whole;

        void Draw(string[] lines, GameTextStyle style, float size, UiToken ink, float step)
        {
            foreach (var line in lines)
            {
                d.Text(x, top, line, style, size, ink);
                whole &= !line.EndsWith('…');
                top += step;
            }
        }
    }

    // A clash row's control pressed. While a key is captured the rows do nothing (the listening cap pressed again stops, as a
    // listening cell does); while a new key is asked about, either control answers Cancel and goes to the action.
    private void Press(ShellPageContext ctx, ClashPress press)
    {
        var t = press.Row;
        var listening = Capture.Armed && _from is not null && Capture.Id == t.Action.Id && Capture.Device == t.Column &&
                        Capture.Index == t.Slot;
        if (Capture.Armed && !(listening && press.OnCap && !Capture.RefusedJustNow)) return;
        var now = ClockForTests?.Invoke() ?? Environment.TickCount64;
        // the second click of a double-click, on what came up where the pressed one stood (DoubleClickMs; the pointer only)
        if (!ctx.NavVisible && now - _pressedAt < DoubleClickMs && press.Top < _pressedBottom && press.Bottom > _pressedTop) return;
        (_pressedAt, _pressedTop, _pressedBottom) = (now, press.Top, press.Bottom);
        if (listening) StopCapture();
        else if (_asked is not null)
        {
            Answer(false);
            GoTo(t);
        }
        else if (!press.OnCap) GoTo(t);
        else if (t.Cap is { } cap)
        {
            var from = new RowCapture(_selected, _column, _index, t.Action.Id, t.Column, t.Slot, cap);
            StartCapture(t.Action, t.Column, t.Slot);  // the list's own capture
            if (Capture.Armed) _from = from;
        }
    }

    // A clash row's name: that action, at the cell of its key that clashes, never hidden by the search or a filter.
    private void GoTo(ClashRow t)
    {
        var a = t.Action;
        _from = null;
        _changed = null;
        _held = null;
        _restoreCell = false;  // not the cell a capture just answered came from
        _captureCell = null;
        Unhide(a);
        if (_selected != a.Id) UiGameLook.PlaySound(UiSound.Focus);
        (_selected, _column, _index) = (a.Id, t.Column, t.Slot);
        if (_confirmGroup is not null && GroupOf(a.Id)?.Name != _confirmGroup) _confirmGroup = null;
        _pendingFocus = CellKey(a.Id, t.Column, t.Slot);
    }

    // Only what hides the action goes off (the search's term, a filter), and the player is told.
    private void Unhide(KeyAction a)
    {
        if (Shows(_shown, a.Id)) return;
        if (!string.IsNullOrWhiteSpace(_search) && !Shows(KeysModel.Filter(_groups, _search, false, false, _clashes), a.Id)) _search = "";
        if (_changedOnly && !Shows(KeysModel.Filter(_groups, "", false, true, _clashes), a.Id)) _changedOnly = false;
        if (_conflictsOnly && !Shows(KeysModel.Filter(_groups, "", true, false, _clashes), a.Id)) _conflictsOnly = false;
        Reshow();
        Hud.Toast(KilnText.T("keyspage.toast.unhidden", ("action", a.Name)), ToastKind.Info, 3);
    }

    // Who uses the key that is asked about already: worked out once per question and state of the bindings, not every frame.
    private List<(KeyAction Action, KeyChord Key)> UsedByNew(KeyChange q)
    {
        if (!ReferenceEquals(_usedFor, q) || !ReferenceEquals(_usedIn, _groups))
            (_usedFor, _usedIn, _used) = (q, _groups, KeysModel.UsedBy(_groups, q.Action, q.New));
        return _used;
    }

    private KeyChange? _usedFor;
    private IReadOnlyList<KeyGroup>? _usedIn;
    private List<(KeyAction Action, KeyChord Key)> _used = [];

    // The side panel's buttons for the action shown (top to bottom; KeysModel.InfoButtons).
    private IReadOnlyList<KeysButton> InfoButtons(KeyAction? a, KeyAction? listening, KeyChange? asked) =>
        KeysModel.InfoButtons(a, listening is null ? _column : Capture.Device, listening, _confirmGroup is not null,
            a is not null && GroupOf(a.Id) is { CanReset: true }, listening is null ? _index : Capture.Index, asked: asked is not null);

    // "Change F9 to K?", the keys as their cells show them
    private static string Question(KeyChange q)
    {
        var mod = q.Action.Emf;
        string Words(KeyChord k) => mod is not null && EmfKeys.NameOf(k) is { } name ? EmfKeys.Show(name)
            : k.IsPad ? KeysModel.PadWords(k) : KeyLayout.Show(k);
        return q.Old.IsNone && mod is not { Face.Length: > 0 }
            ? KilnText.T("keyspage.info.bind", ("to", Words(q.New)))
            : KilnText.T("keyspage.info.change", ("from", q.Old.IsNone ? mod!.Face : Words(q.Old)), ("to", Words(q.New)));
    }

    private const string InfoIcon = "icons.genericIcons.edit";

    /// <summary>How long after a press on one of the side panel's buttons the panel takes no other press, in milliseconds (Windows'
    /// default double-click time). The buttons stand from the panel's foot up, so a press that changes them puts another one where
    /// the pressed one stood: Unbind where Cancel or Cancel rebind stood, Reset (or the owner's reset) where Unbind stood, Unbind
    /// where Reset stood, Keep where the owner's reset stood, "Add a second key" where Cancel or Cancel rebind stood and Cancel
    /// where it stood. (While the page listens "Add a second key" stands over Cancel rebind and Unbind, which stay where they were,
    /// and a press on it leaves only Cancel rebind at the foot, clear of its place.) The second click of a double-click is not
    /// meant for what came up. Measured on <see cref="Environment.TickCount64"/>: real time, the same at any frame rate and while
    /// the game is paused. Only the pointer is held: Enter and a controller's A press the button with the focus, and a button that
    /// comes up has none (an answer sends it back to the cell, as Reset and Unbind do on a controller; the owner's reset gives it
    /// to Keep, the safe answer). Only a click on a button that reaches into the place the pressed one stood in is held (its
    /// height: the buttons stand one under another), not only one whose top is there: when the buttons change size (the full ones
    /// and the compact ones, FootOf) the button under the second click can stand part of a step higher or lower. A quick click on
    /// another of the buttons is a press of its own.</summary>
    private const int DoubleClickMs = 500;

    // When a press here last changed the panel's buttons (Environment.TickCount64, or ClockForTests), and the top and bottom
    // of the place it stood in (render thread only)
    private long _pressedAt = long.MinValue / 2;
    private float _pressedTop, _pressedBottom;

    // When a click on the new "Listening…" cell of a second key ended its capture, and that cell's column, top and bottom: the
    // cell goes and the next row moves up under the pointer, so the second click of a double-click would start a capture for
    // another action. Held as the panel's buttons are: the pointer only, and only a cell that reaches into that place.
    private long _cellGoneAt = long.MinValue / 2;
    private KeyDevice _cellGoneDevice;
    private float _cellGoneTop, _cellGoneBottom;

    /// <summary>Tests: the last press on the side panel is long ago.</summary>
    internal void ForgetPressForTests() => _pressedAt = long.MinValue / 2;

    /// <summary>Tests: the clock of the double-click guard (Environment.TickCount64 when null).</summary>
    internal Func<long>? ClockForTests;

    private void DrawButtons(SystemDraw d, PageRect r, float x0, KeyAction? a, KeyAction? listening, KeyChange? asked,
        IReadOnlyList<KeysButton> buttons, Foot foot)
    {
        var ui = d.Ui;
        var step = foot.Step;
        var room = r.Right - d.U(35) - x0;
        var focusKeep = false;
        // a question stands right over its two answers (FootOf: its lines that fit)
        if (foot.AskLines > 0)
            d.Paragraph(x0, d.FootBottom(r) - buttons.Count * step - foot.AskHeight, room, foot.Ask, GameTextStyle.UiBody, 22, UiToken.Ink,
                maxLines: foot.AskLines);
        if (asked is not null)
        {
            if (_showAsked) ui.ShowFocus();
            (focusKeep, _showAsked, _focusAsked) = (_focusAsked, _focusAsked, false);
        }
        else if (listening is null && _confirmGroup is not null)
        {
            focusKeep = _focusConfirm;
            _focusConfirm = false;
        }
        var y = d.FootBottom(r) - buttons.Count * step + foot.Gap;
        var toButtons = _toButtons;
        _toButtons = false;
        foreach (var b in buttons)
        {
            if (Button(b, a, listening, asked, focusKeep) is not { } button) continue;
            var (label, kind, act, focus) = button;
            d.At(x0, y);
            // the next control: the safe answer, or the first button when a controller's Right came from a row
            if (focus || toButtons) ui.FocusKeyboardHere();
            toButtons = false;
            var pressed = PanelButton(d, label, kind, focus, foot.Compact, x0, y, room, step - foot.Gap, b == KeysButton.ResetOwner, out var tip);
            _onButtons |= ui.LastWidget.Focused;
            if (b == buttons[0] && ui.LastWidget.Focused && _panelHasRows && listening is null && !d.Ctx.ModalUp)
                _upToRows = ui.KeyPressed(UiKey.Up, claim: true) | ui.KeyPressed(UiKey.GamepadDpadUp, claim: true);
            var (top, bottom) = (y, y + step - foot.Gap);  // the button's own height: its step less the gap under it
            if (tip != null && (ui.LastWidget.Hovered || (ui.LastWidget.Focused && d.Ctx.NavVisible)))
                d.Tip(x0, (top + bottom - d.Measure(tip, GameTextStyle.UiControl, 21).H) / 2, tip, r.Right - d.U(12));
            y += step;
            if (!pressed) continue;
            // the press that was captured reaches ImGui too (Enter, Space, a controller's A): it never answers its own question,
            // nor presses "Add a second key" while the page listens (that would drop the question it just asked)
            if ((b is KeysButton.KeepKey or KeysButton.ConfirmKey || (b is KeysButton.AddKey && listening is not null)) &&
                UiEngine.CaptureJustEnded(BoxId)) continue;
            var now = ClockForTests?.Invoke() ?? Environment.TickCount64;
            // the second click of a double-click: this button came up where the pressed one stood (DoubleClickMs; the pointer
            // only, and only a button that reaches into that place: the second click lands there, and so on this button too)
            if (!d.Ctx.NavVisible && now - _pressedAt < DoubleClickMs && top < _pressedBottom && bottom > _pressedTop) continue;
            // every press but the raw ID's changes the buttons (an answer, Cancel rebind, Unbind, Reset, the owner's reset)
            if (b is not KeysButton.Raw) (_pressedAt, _pressedTop, _pressedBottom) = (now, top, bottom);
            act();
            // a controller's press that takes its button away (Reset, Unbind, the owner's question answered) would leave the
            // focus on nothing: it goes back to the cell
            if (d.Ctx.Device == ShellDevice.Gamepad && listening is null && a is not null &&
                b is KeysButton.Reset or KeysButton.Unbind or KeysButton.Keep or KeysButton.ResetGroup)
                BackToCell(a);
        }
        // a controller's Left (the D-pad: claimed while a button has the focus; or the left stick) on a button goes back to the
        // row's cell
        if (_onButtons && listening is null && a is not null && (ui.KeyPressed(UiKey.GamepadDpadLeft, claim: true) | _stick < 0)) BackToCell(a);
    }

    // The owner's reset was answered: the focus goes back to the cell the panel shows, not to one a capture started from.
    private void RestoreSelected()
    {
        if (_selected is { } id) _captureCell = CellKey(id, _column, _index);
        _restoreCell = true;
    }

    // The focus back on the side panel's action's cell: the one it was chosen with (_column, the column its Unbind is for).
    // A panel kept on an action a filter took from the list after a row's change: the nearest row that is left, or the filter.
    private void BackToCell(KeyAction a)
    {
        _restoreCell = false;
        if (!Shows(_shown, a.Id))
        {
            if (Find(KeysModel.NextShown(_sorted, _shown, a.Id)) is { } next)
                _pendingFocus = CellKey(next.Id, next.Accepts(_column) ? _column : KeyDevice.Keyboard);
            else _toFilter = true;
            return;
        }
        _pendingFocus = CellKey(a.Id, _column, _index);
    }

    // One side-panel button: its label (with its ImGui id), look, deed and whether it takes the focus. Keep and Confirm answer
    // the question the panel shows (asked), not one asked since.
    private (string Label, UiButtonKind Kind, Action Do, bool Focus)? Button(KeysButton b, KeyAction? a, KeyAction? listening,
        KeyChange? asked, bool focusKeep)
    {
        switch (b)
        {
            case KeysButton.Cancel:
                return (KilnText.T("keyspage.cancel") + "##kiln.keys.cancel", UiButtonKind.Secondary, () =>
                {
                    StopCapture();
                    UiGameLook.PlaySound(UiSound.Cancel);
                }, false);
            case KeysButton.Unbind when (listening ?? a) is { } one:
            {
                // the listening column's key, else the selected cell's; a one-key action has one key, on either column
                KeyDevice? column = one.OneKey ? null : listening is not null ? Capture.Device : _column;
                var index = listening is null ? _index : Capture.Index;
                var second = column is { } shown && one.Slot(shown, index) is { Second: true };  // the second key goes whole
                var label = column switch
                {
                    KeyDevice.Keyboard => KilnText.T(second ? "keyspage.remove_key" : "keyspage.unbind_keyboard"),
                    KeyDevice.Controller => KilnText.T(second ? "keyspage.remove_button" : "keyspage.unbind_controller"),
                    _ => KilnText.T("keyspage.unbind"),
                };
                return (label + "##kiln.keys.unbind", UiButtonKind.Secondary, () => Unbind(one, column, index), false);
            }
            case KeysButton.KeepKey:
                return (KilnText.T("keyspage.keep_key") + "##kiln.keys.keepkey", UiButtonKind.Secondary, () => Answer(false, asked), focusKeep);
            case KeysButton.ConfirmKey:
                return (KilnText.T("keyspage.confirm") + "##kiln.keys.confirm", UiButtonKind.Primary, () => Answer(true, asked), false);
            case KeysButton.Keep:
                return (KilnText.T("keyspage.keep") + "##kiln.keys.keep", UiButtonKind.Secondary, () =>
                {
                    _confirmGroup = null;
                    RestoreSelected();
                }, focusKeep);
            case KeysButton.ResetGroup when _confirmGroup is { } group:
                return (KilnText.T("keyspage.reset_group") + "##kiln.keys.resetgroup", UiButtonKind.Destructive, () => ResetGroup(group), false);
            case KeysButton.AddKey when (listening ?? a) is { } one:
            {
                // while a cell listens (a mouse's click: the left and right buttons are never captured) it is that cell's column;
                // the new capture ends that one with its key unchanged (StartCapture), and Cancel rebind goes back to it
                var column = listening is null ? _column : Capture.Device;
                var from = listening is null ? _index : Capture.Index;
                if (one.FreeSecond(column) is null) return null;
                var label = KilnText.T(column == KeyDevice.Controller ? "keyspage.add_button" : "keyspage.add_key");
                return (label + "##kiln.keys.addkey", UiButtonKind.Secondary, () =>
                {
                    (_selected, _column, _index) = (one.Id, column, from);
                    StartCapture(one, column, one.Count(column));
                }, false);
            }
            case KeysButton.Reset when a is not null:
                return (KilnText.T("keyspage.reset") + "##kiln.keys.reset", UiButtonKind.Secondary, () =>
                {
                    if (a.Emf is { } row)
                    {
                        if (!ResetEmf(row)) return;
                    }
                    else if (!a.OneKey && a.Slot(_column, _index) is { } slot)
                        KeyBindings.EditSlot(a.Id, slot.Id, null, saveNow: false, a.BindingToken);
                    else KeyBindings.ResetSoon(a.Id, a.BindingToken);
                    UiGameLook.PlaySound(UiSound.Confirm);
                }, false);
            case KeysButton.ResetOwner when a is not null && GroupOf(a.Id) is { CanReset: true } g:
                return (TextFit.NoId(KilnText.T("keyspage.reset_owner", ("owner", g.Name))) + "##kiln.keys.resetowner", UiButtonKind.Secondary, () =>
                {
                    _confirmGroup = g.Name;
                    _focusConfirm = true;
                }, false);
            case KeysButton.HudMouseMode:
                return (HudMouseKey.ModeLabel + "###kiln.keys.hudmouse", UiButtonKind.Secondary, HudMouseKey.SwitchMode, false);
            case KeysButton.Raw:
                return ((_raw ? KilnText.T("keyspage.hide_raw") : KilnText.T("keyspage.show_raw")) + "##kiln.keys.raw", UiButtonKind.Secondary,
                    () => _raw = !_raw, false);
            default:
                return null;
        }
    }

    // Unbinds one column's key of the action (column), or both (null: a one-key action).
    private void Unbind(KeyAction a, KeyDevice? column, int index)
    {
        if (a.Menu || a.Emf is not null || a.External) return;
        if (Capture.Armed) StopCapture();
        if (column is { } device && a.Slot(device, index) is { Second: true } extra)
        {
            // the second key is removed by resetting its slot (its default is no key; no "None" is written), and its cell
            // goes with it: the focus goes to the column's first
            KeyBindings.EditSlot(a.Id, extra.Id, null, saveNow: false, a.BindingToken);
            _index = 0;
            _restoreCell = false;
            _pendingFocus = CellKey(a.Id, device, 0);
        }
        else if (column is { } own && a.Slot(own, index) is { } slot)
            KeyBindings.EditSlot(a.Id, slot.Id, KeyChord.None, saveNow: false, a.BindingToken);
        else KeyBindings.RebindSoon(a.Id, KeyChord.None, column is null ? null : column == KeyDevice.Controller, a.BindingToken);
        UiGameLook.PlaySound(UiSound.Confirm);
    }

    private void ResetGroup(string group)
    {
        _confirmGroup = null;
        RestoreSelected();
        if (_groups.FirstOrDefault(g => g.Name == group) is not { CanReset: true } g) return;
        var queued = false;
        foreach (var a in g.Actions)
        {
            if (!a.Changed) continue;
            if (a.Emf is { } row)
            {
                if (!ResetEmf(row)) return;
                queued = true;
            }
            else KeyBindings.ResetSoon(a.Id, a.BindingToken);
        }
        UiGameLook.PlaySound(UiSound.Confirm);
        if (!queued) Hud.Toast(KilnText.T("keyspage.toast.reset", ("owner", group)), ToastKind.Success, 2.5);
    }
}
