// SPDX-License-Identifier: MIT
// The Kiln shell's Settings section (the in-game UI redesign, 0.2.0-dev.32.2, lane C3; DESIGN.md "Settings and actions",
// "Controller and feedback"; plates 02, 16, 17, 08; the mock's settings.js and style.css as the pixel reference):
//  - the directory (route ""): the SETTINGS title, the search box with its clear X (Ctrl+F, Y / Triangle), "Kiln preferences"
//    (Kiln, Graphics side by side on one compact line) and "Mod settings" (each mod with settings, by name, in the scroll list
//    of one-line rows), each with its icon, name, setting count and its Modified / Needs restart badge; one opens the owner's
//    form; the search finds an owner by its name, mod id or one of its settings (a row found only through settings has a
//    second line naming them);
//  - an owner's form (route "owner:<id>"): "‹ Settings" back, the owner's name, its fields by section as visual pickers
//    (toggle, slider with wheel steps and a typed value, drop-down, swatches, item slots, text), applied as they change (no
//    Apply button), a search box under the name (Ctrl+F, Y / Triangle) that leaves the matching ones under their own captions
//    (the mod's own pages and notes hide while it has a term; cleared, the form is where it was, or at the match the player
//    went to), the mod's own pages (Ui.AddConfigPage, drawn by the mod) and action rows (Ui.AddSettingsActions), Undo (the
//    owner's last change), Reset to defaults (asked first, with the number of settings the search hides; kept locked
//    values, undoable) and, for a mod Kiln remembers a window or screen of, Clear UI placement (asked first too:
//    UiPlacements.RemoveMod; on a second row of the bar where the form is too narrow for the three) pinned under it, and the
//    inspector beside it (SettingsInspector.cs) explaining the field focused or pointed at.
// Back leaves the form for the directory with the owner's row focused again (the shell's focus memory). Where kiln.ui has no
// game-look widgets (an older kiln-ui.dll) today's Settings page is drawn instead. The model is SettingsForm.cs, the sources
// KilnSettingsPage.cs. Render thread.
using System.Globalization;
using System.Numerics;

namespace Kiln;

internal static partial class KilnShell
{
    static partial void SettingsPage(ref IKilnPage? page) => page = new PageSettings();
}

/// <summary>The Settings section: the directory of owners and an owner's form with the inspector.</summary>
internal sealed partial class PageSettings : IKilnPage
{
    // the design's sizes, UI units (style.css: .directory, .ownerrow, .settingrow, .backline, .panelhead, .actions)
    internal const float DirectoryWidth = 1120, BarHeight = 84;
    // the bar's buttons (kiln.ui.widgets' compact .action, widgets_state.h): 40 units tall, 23 under the bar's rule, 10 apart;
    // at least 120 units wide, else the label and 19 units each side. A button that would run past the bar's right edge
    // (Clear UI placement on a narrow form: 1280 x 720 at a 150 % Kiln size) starts a row of its own BarRow units lower, and
    // the bar is that much taller (BarLayout)
    internal const float BarButtonTop = 23, BarGap = 10, BarRow = 50, BarButtonMin = 120, BarButtonPad = 19;
    // the directory's rows (HadToRegister 12-01: "only around 4-6 mods showing before you have to scroll"; were 82 units each,
    // Kiln's two rows over the mod list): Kiln's owners side by side as tiles on one line of KilnTile units, then the mod
    // list's rows of ModRow units, one line each (the name, the setting count on the right) with the mod's icon in a slot
    // of ModIcon units (was 56), so about twice as many mods show; the tiles and rows grow with the player's text scale (Grow)
    internal const float KilnTile = 48, KilnTileGap = 16, KilnToMods = 30, ModRow = 48, ModIcon = 34;
    // a field's row (0.2.0-dev.32.3, HadToRegister: "a lot of excess vertical space in each entry"; was 78 units for every row):
    // one compact line for the name and its picker, a taller row only when a smaller second line (a note) is under the name,
    // a row of tiles as tall as its tiles need with a margin over and under them, and an error's line under the row
    internal const float FieldRow = 48, NoteRow = 62, ErrorLine = 22, TileMargin = 7;
    // the scroll bar's gutter the rows give up while the form scrolls; a row of tiles is laid out leaving it whether or not the
    // bar shows (kiln#340: tiles on two lines without the bar, a drop-down with it, would bring the bar and take it away
    // every frame when that crossed the view's height)
    internal const float ScrollGutter = 16;
    // a form's search box under its title (as the directory's: 47 units high, 31 in from the panel's sides), and where the fields'
    // region begins under it; a form with no fields has no box and its region begins at 137 as before
    internal const float FormSearchTop = 124, FormSearchBody = 183, FormBody = 137;
    // how much lower the search box and the fields under it go per whole step of text scale above 1: the title's lower half
    private const float TitleGrow = 30;
    // the pickers' height in a row (the toggle is kiln.ui.widgets' compact switch, 31 units)
    internal const float ControlRow = 36;
    // a group caption's centre to the first row under it (plates 02 and 16: 22 and 13 units)
    internal const float CaptionToRow = 22, CaptionToField = 13;
    // the form's share of the work area beside the inspector (style.css .form-split: 1.5fr 0.86fr)
    internal const float FormShare = 1.5f / (1.5f + 0.86f);
    // bounded per-owner session view-state cache (inspected field and scroll position)
    internal const int OwnerStateLimit = 64;
    private const int ScrollRestoreFrames = 3;

    // Reveal: the inspected setting is a match of the form's search the player went to: the whole form comes back with it in view
    internal readonly record struct OwnerViewState(string? Inspected, float ScrollUnits, float Grow, bool HasScroll, bool Reveal = false);

    private readonly record struct PendingScroll(string OwnerId, float ScrollUnits, float Grow, int FramesLeft, bool ForceNextFrame);

    // what an owner's form shows is read again this often (a server's value, kiln.json edited by hand), and at once after a change
    // made here or saved by the tick (a config's entries are built anew on each read: hundreds of settings cost a frame)
    internal const double FormRefreshMs = 250;

    private readonly SettingsEditor _editor = new();
    private readonly SettingsOwners.Target _target = new();
    private readonly SettingsInspector _inspector = new();
    private readonly UiScrollList _list = new();
    private string _query = "";
    // the directory's rows: the owners' ids (read twice a second) and each owner as read last (one is read again a frame)
    private List<SettingsOwner>? _owners;
    private string[] _ids = [];
    private readonly Dictionary<string, SettingsOwner> _known = new(StringComparer.Ordinal);
    private double _idsAt = double.NegativeInfinity;
    private int _next;
    private (int Text, long Locales) _ownersWords = (-1, -1);
    // the open form's owner as read last, and what made it (FormOwner)
    private SettingsOwner? _form;
    private IReadOnlyList<SettingField> _formPlan = [];
    private double _formAt;
    private (long Changes, long Saves, long Configs, int Text, long Locales) _formSeen = (-1, -1, -1, -1, -1);
    private string _route = "";
    private string? _inspected, _lastFocus, _lastHover, _lastCaption;
    // transient highlighted choice while browsing an open drop-down or swatch/item tile row (read-only preview state)
    private string? _popupField, _popupChoice;
    private string? _tileField, _tileChoice;
    private (string? Field, int Index) _frameTileFocus, _frameTileHover, _lastTileFocus;
    private string? _frameTileClicked;
    private readonly SettingPreviewTileBrowse _tileBrowse = new();
    private Vector2? _lastTilePointer;
    // the open form's search term (kept while its form is the route, also across a closed menu; cleared when the form is left),
    // and the term a directory search hands the form it opens (CarriesTerm; null: none)
    private string _formTerm = "";
    private string? _carried;
    // the term the form was drawn with last (trimmed), the setting explained before it was searched, the match the player moved
    // the focus to since (null: none; the page's own focus on the first match is no choice of theirs: _askedFocus), and a
    // setting to bring into view once the whole form is laid out again
    private string _shownTerm = "";
    private string? _beforeTerm, _picked, _askedFocus, _reveal;
    // the settings the term leaves, and the names in the file of those only that has it for: made again when the owner is read
    // again or the term changed
    private (IReadOnlyList<SettingField>? Of, string Term, IReadOnlyList<SettingField> Fields, Dictionary<string, string>? Names) _shown = (null, "", [], null);
    private readonly ModListSort _sort = new(ModsSort.LoadOrder);  // the directory's mods' order (for the session); Kiln's own stay first
    private readonly List<SettingsOwner> _sorted = [];  // the directory's mods in the sort's order, filled again each frame
    private readonly SettingsSearch _search = new();
    private Action? _confirmReset;  // the reset the bar's question waits to run (null: no question)
    // the clear-placement the bar's question waits to run (null: no question): the owner's name for its words, what to run
    private (string Owner, Action OnYes)? _confirmPlacement;
    private readonly Dictionary<string, OwnerViewState> _ownerState = new(StringComparer.Ordinal);
    private readonly List<string> _ownerOrder = [];
    private readonly HashSet<string> _seenThisSession = new(StringComparer.Ordinal);
    private PendingScroll? _pendingScroll;
    private bool _wasHidden;
    private bool _enteringForm;
    private bool _inspectedExplicit;
    private int _sessionGeneration;
    private string? _profile;

    /// <summary>An owner id's source (SettingsOwners.Source; tests: a source that fails).</summary>
    internal Func<string, ISettingsSource?> SourceOf = SettingsOwners.Source;

    /// <summary>The route whose form threw while it was drawn (FormFailed: its note shows until it is opened again); null: none.</summary>
    internal string? Failed => _failed;

    private string? _failed;
    private readonly HashSet<string> _failedSaid = new(StringComparer.Ordinal);  // the owners whose throw was logged

    /// <summary>Tests and the preview: the field inspected first on an owner's form (null: its first field).</summary>
    internal string? Inspected
    {
        get => _inspected;
        set
        {
            _inspected = value;
            _inspectedExplicit = value is not null;
        }
    }

    /// <summary>Tests: remembered view state for <paramref name="ownerId"/>, or null if none.</summary>
    internal OwnerViewState? SavedOwnerState(string ownerId) =>
        _ownerState.TryGetValue(ownerId, out var st) ? st : null;

    /// <summary>Tests: whether a form scroll restore is still settling.</summary>
    internal bool HasPendingScroll => _pendingScroll is not null;

    /// <summary>The directory's search term.</summary>
    internal string Query
    {
        get => _query;
        set => _query = value ?? "";
    }

    /// <summary>The open form's search term (tests).</summary>
    internal string FormTerm
    {
        get => _formTerm;
        set => _formTerm = value ?? "";
    }

    /// <summary>The form's live-apply model (tests).</summary>
    internal SettingsEditor Editor => _editor;

    /// <summary>What the page applies changes through (tests).</summary>
    internal SettingsOwners.Target Target => _target;

    /// <summary>The side panel (tests: its focus).</summary>
    internal SettingsInspector Inspector => _inspector;

    /// <summary>Tests: transient choice value currently highlighted for the inspected setting, or null.</summary>
    internal string? HighlightedChoice => _inspected is { } k ? HighlightedChoiceFor(k) : null;

    private string? HighlightedChoiceFor(string fieldKey) =>
        string.Equals(_popupField, fieldKey, StringComparison.Ordinal) ? _popupChoice
        : string.Equals(_tileField, fieldKey, StringComparison.Ordinal) ? _tileChoice
        : null;

    private void ClearTransientChoice()
    {
        _popupField = _popupChoice = null;
        _tileField = _tileChoice = null;
        _frameTileFocus = _frameTileHover = _lastTileFocus = default;
        _frameTileClicked = null;
        _tileBrowse.Reset();
        _lastTilePointer = null;
    }

    public ShellSection Section => ShellSection.Settings;

    public int Badge => 0;

    /// <summary>The owner a route shows, or null for the directory.</summary>
    internal static string? OwnerOf(string route) => route.StartsWith("owner:", StringComparison.Ordinal) ? route[6..] : null;

    /// <summary>Restored scroll position in pixels for <paramref name="savedScrollUnits"/> (scroll pixels / UI scale when
    /// saved) at the current <paramref name="scale"/> and text-scale <paramref name="grow"/>, clamped to <c>0..maxScrollPx</c>.</summary>
    internal static float RestoreScrollPixels(float savedScrollUnits, float savedGrow, float scale, float grow, float maxScrollPx)
    {
        if (!float.IsFinite(savedScrollUnits) || savedScrollUnits <= 0f || !float.IsFinite(maxScrollPx) || maxScrollPx <= 0f)
            return 0f;
        var s = float.IsFinite(scale) && scale > 0f ? scale : 1f;
        var g0 = float.IsFinite(savedGrow) && savedGrow > 0f ? savedGrow : 1f;
        var g1 = float.IsFinite(grow) && grow > 0f ? grow : 1f;
        var px = savedScrollUnits * s * (g1 / g0);
        if (!float.IsFinite(px)) return 0f;
        return Math.Clamp(px, 0f, maxScrollPx);
    }

    /// <summary>Clears in-memory session state (saved scroll/selection per owner, search, editor history, inspector draft
    /// and reset prompt) on profile change or session restart.</summary>
    internal void ResetSession()
    {
        _ownerState.Clear();
        _ownerOrder.Clear();
        _seenThisSession.Clear();
        _pendingScroll = null;
        _wasHidden = false;
        _enteringForm = false;
        _inspected = null;
        _inspectedExplicit = false;
        _lastFocus = _lastHover = null;
        ClearTransientChoice();
        _route = "";
        _confirmReset = null;
        _confirmPlacement = null;
        ForgetItems();
        ForgetSections();
        _query = "";
        _formTerm = "";
        _carried = null;
        ForgetTerm();
        _shown = (null, "", [], null);
        _list.ScrollToTop();
        _owners = null;
        _form = null;
        _failed = null;
        _editor.Reset();
        _inspector.Reset();
        _profile = null;
        _sessionGeneration++;
    }

    public bool IsValidLocation(string route, string? detail)
    {
        if (OwnerOf(route) is not { } id) return true;
        if (SourceOf(id) is not null) return true;
        ForgetOwner(id);
        return false;
    }

    private void CheckProfile()
    {
        string? dir;
        try { dir = KilnPaths.Config; }
        catch (Exception) { return; }
        if (dir is null) return;
        if (_profile is null)
        {
            _profile = dir;
            return;
        }
        if (string.Equals(_profile, dir, StringComparison.Ordinal)) return;
        ResetSession();
        _profile = dir;
    }

    private void RememberOwner(string ownerId, OwnerViewState state)
    {
        if (_ownerState.ContainsKey(ownerId))
        {
            _ownerOrder.Remove(ownerId);
        }
        else if (_ownerOrder.Count >= OwnerStateLimit)
        {
            var oldest = _ownerOrder[0];
            _ownerOrder.RemoveAt(0);
            _ownerState.Remove(oldest);
        }
        _ownerOrder.Add(ownerId);
        _ownerState[ownerId] = state;
    }

    private void ForgetOwner(string ownerId)
    {
        _ownerState.Remove(ownerId);
        _ownerOrder.Remove(ownerId);
    }

    private void SaveInspected(string ownerId, string? inspected, bool reveal = false)
    {
        if (_ownerState.TryGetValue(ownerId, out var prev))
            RememberOwner(ownerId, prev with { Inspected = inspected, Reveal = reveal });
        else if (inspected is not null)
            RememberOwner(ownerId, new OwnerViewState(inspected, 0f, 1f, false, reveal));
    }

    // the form's search is over or was never begun
    private void ForgetTerm()
    {
        _shownTerm = "";
        _beforeTerm = _picked = _askedFocus = _reveal = null;
    }

    // The form is drawn with another term than before. A term's matches start at the top with the first of them explained; with
    // the term gone the form is where it was before the search, or at the match the player went to.
    private void TermChanged(string ownerId, string term)
    {
        ClearTransientChoice();
        if (_shownTerm.Length == 0) _beforeTerm = _inspected;
        _shownTerm = term;
        if (term.Length > 0)
        {
            _picked = _askedFocus = _reveal = null;
            _inspected = null;
            _pendingScroll = new PendingScroll(ownerId, 0f, 1f, 2, false);
            return;
        }
        var picked = _picked;
        _inspected = picked ?? _beforeTerm;
        ForgetTerm();
        _reveal = picked;
        _pendingScroll = _ownerState.TryGetValue(ownerId, out var saved) && saved.HasScroll
            ? new PendingScroll(ownerId, saved.ScrollUnits, saved.Grow, ScrollRestoreFrames, false) : new PendingScroll(ownerId, 0f, 1f, 2, false);
    }

    private void EnterOwner(string ownerId)
    {
        var hasSaved = _ownerState.TryGetValue(ownerId, out var saved);
        _enteringForm = hasSaved && (saved.Inspected is not null || saved.HasScroll);
        if (!_inspectedExplicit) _inspected = hasSaved ? saved.Inspected : null;
        _openFor = _inspectedExplicit ? _inspected : null;
        _inspectedExplicit = false;
        if (hasSaved && saved.HasScroll)
            _pendingScroll = new PendingScroll(ownerId, saved.ScrollUnits, saved.Grow, ScrollRestoreFrames, false);
        else if (hasSaved || _sessionGeneration > 0 && _seenThisSession.Add(ownerId))
            _pendingScroll = new PendingScroll(ownerId, 0f, 1f, 2, false);  // (seen only through a search: its whole list has no scroll yet)
        else
            _pendingScroll = null;
        // a term filters the form: the scroll saved for the whole list does not fit it
        if (SettingsDirectory.Term(_formTerm).Length > 0) _pendingScroll = null;
        else if (hasSaved && saved.Reveal) _reveal = saved.Inspected;
    }

    public void Draw(UiDraw ui, ShellPageContext ctx)
    {
        _nowMs = ctx.NowMs;
        CheckProfile();
        if (!UiWidgets.Available)
        {
            ShellLegacyPages.For(ShellSection.Settings).Draw(ui, ctx);  // an older kiln-ui.dll: today's page
            return;
        }
        var open = ctx.Nav.IsOpen;
        if (open && ctx.Entry == ShellEntry.Reselected && ctx.Route.Length > 0) ctx.PopToRoot();
        if (ctx.Route != _route)
        {
            _editor.Flush(_target, ctx.NowMs);  // a gesture left behind applies before the page changes
            // the owner left: save its inspected field and refresh its directory row's count and marker now
            if (OwnerOf(_route) is { } left)
            {
                if (_shownTerm.Length > 0) SaveInspected(left, _picked ?? _beforeTerm, _picked is not null);
                else SaveInspected(left, _inspected);
                _known.Remove(left);
                _formTerm = "";  // the form is left: its search is not kept (the saved scroll is of the whole list)
            }
            ForgetTerm();
            ForgetItems();
            ReleaseSectionFields();
            _owners = null;
            _form = null;
            _route = ctx.Route;
            _confirmReset = null;
            _confirmPlacement = null;
            _lastFocus = _lastHover = null;
            ClearTransientChoice();
            _inspector.ReleasePreviews();
            _failed = null;  // another selection: a form that threw is read again
            _pendingScroll = null;
            if (OwnerOf(_route) is { } next)
            {
                if (open) _wasHidden = false;
                _formTerm = _carried ?? "";
                _carried = null;
                EnterOwner(next);
            }
            else
            {
                _inspected = null;
                _inspectedExplicit = false;
                _enteringForm = false;
                if (open) _wasHidden = false;
            }
        }
        else if (open && _wasHidden)
        {
            _wasHidden = false;
            if (OwnerOf(ctx.Route) is { } reopened)
            {
                _lastFocus = _lastHover = null;
                ClearTransientChoice();
                EnterOwner(reopened);
            }
        }
        var t = UiGameLook.Tokens;
        if (OwnerOf(ctx.Route) is { } id && SourceOf(id) is { } src)
        {
            if (_failed == ctx.Route) DrawFailed(ui, ctx, t, id);
            else
            {
                try
                {
                    DrawForm(ui, ctx, t, id, src);
                }
                catch (Exception e)
                {
                    FormFailed(ctx.Route, id, e);
                }
            }
        }
        else
        {
            if (OwnerOf(ctx.Route) is { } gone)
            {
                ForgetOwner(gone);
                ReleaseSectionFields();
                _form = null;
                _pendingScroll = null;
                _inspected = null;
                _inspectedExplicit = false;
                ClearTransientChoice();
                _inspector.ReleasePreviews();
            }
            if (ctx.Route.Length > 0) ctx.PopToRoot();  // the owner went away (its mod unloaded)
            DrawDirectory(ui, ctx, t);
        }
    }

    private double _nowMs;

    // a locked value's inspect mark: the box of the game's diamond (which fills about 83 % of it) and its gap after the value,
    // in units: plate 16's " ◇", 20 units across, 6 after the digits
    private const float LockMark = 24, LockMarkGap = 4;

    /// <summary>The section changed or the menu closed: a value being typed or dragged applies now, as losing the focus would (a
    /// valid one is saved, a refused one shows its reason on the next visit), and the waiting live saves are due at the next
    /// tick instead of after their burst delay: nothing waits for a visit that may never come.</summary>
    public void Hidden()
    {
        if (OwnerOf(_route) is { } id) SaveInspected(id, _inspected);
        _wasHidden = true;
        ReleaseSectionFields();
        _pendingScroll = null;
        _enteringForm = false;
        _confirmReset = null;
        _confirmPlacement = null;
        ForgetItems();
        ClearTransientChoice();
        _form = null;
        _owners = null;
        Retry();  // the menu closed or the section changed: a form that threw is read again on the next visit
        _editor.Flush(_target, _nowMs);
        _inspector.Forget();  // its exact-value box applies on Enter only, as on focus loss: what was half typed there goes
        ConfigScreens.SaveLiveSoon();
    }

    public bool Back(ShellPageContext ctx)
    {
        if (_confirmReset is not null || _confirmPlacement is not null)
        {
            _confirmReset = null;      // the safe choice: keep the settings
            _confirmPlacement = null;  // the safe choice: keep the placement
            return true;
        }
        if (_itemsOf is not null && OwnerOf(ctx.Route) is { } form)
        {
            CloseItems(form);  // the item page: back to the setting's row
            return true;
        }
        // where the focus is (a field, the inspector's controls) is no level of its own: Back never just moves the focus
        // (GitHub kiln#182)
        _editor.Flush(_target, ctx.NowMs);
        return false;  // the shell pops the form (the directory, the owner's row focused) or closes the menu
    }

    public void Hints(ShellHintList hints, ShellPageContext ctx)
    {
        // the directory's search, or the open form's (a form with no settings has none, nor one that threw)
        if (OwnerOf(ctx.Route) is null || _failed != ctx.Route && _form is { Fields.Count: > 0 })
            hints.Add(ShellHintAction.Search, KilnText.T("shell.hints.search"));
    }

    /// <summary>Target for <see cref="Open"/> that opens the Settings directory (popping any open owner form).</summary>
    internal const string DirectoryTarget = "directory";

    public bool Open(string target, ShellPageContext ctx)
    {
        if (target == DirectoryTarget)
        {
            _carried = null;
            _confirmReset = null;
            _confirmPlacement = null;
            if (ctx.Route.Length > 0) ctx.PopToRoot();
            return true;
        }
        if (!target.StartsWith("owner:", StringComparison.Ordinal)) return false;
        var id = target[6..];
        _carried = null;  // from another page: the form shows all of it
        if (SourceOf(id) is null)
        {
            ForgetOwner(id);
            _confirmReset = null;
            _confirmPlacement = null;
            if (ctx.Route.Length > 0) ctx.PopToRoot();  // an owner that is gone (or never was): the directory, not a stale form
            return false;
        }
        if (OwnerOf(ctx.Route) == id)
        {
            _formTerm = "";  // as a form opened anew: all of it
            ForgetItems();
            Retry();  // its form shows (Settings again from the Mods page): one that threw is read again
            return true;
        }
        _confirmReset = null;
        _confirmPlacement = null;
        using (ctx.Nav.BatchNavigation())
        {
            if (ctx.Route.Length > 0) ctx.PopToRoot();
            ctx.Focused(RowKey(id));  // Back from the form comes to this row
            ctx.Push("owner:" + id);
        }
        return true;
    }

    private static string RowKey(string ownerId) => "owner:" + ownerId;
    private static string FieldKey(string key) => "field:" + key;

    // ---- the directory (plate 02) ----

    // The directory's owners. Which owners there are is read twice a second; an owner new to the list is read at once, and one
    // owner a frame is read again (its count and marker), so a long list of mods with many settings never costs one frame all
    // of it (a config's entries and the fields made of them are built anew on each read).
    internal List<SettingsOwner> Owners(double nowMs)
    {
        var words = (KilnText.Generation, ModLocale.Revision);
        if (words != _ownersWords)
        {
            _ownersWords = words;
            _known.Clear();
            _owners = null;
        }
        if (nowMs - _idsAt > 500 || nowMs < _idsAt)
        {
            _idsAt = nowMs;
            var ids = SettingsOwners.Ids();
            if (!ids.SequenceEqual(_ids)) _owners = null;
            _ids = ids;
            foreach (var gone in _known.Keys.Where(k => Array.IndexOf(_ids, k) < 0).ToArray()) _known.Remove(gone);
        }
        else if (_owners is not null && _ids.Length > 0)
        {
            var at = _next++ % _ids.Length;
            if (_next >= _ids.Length) _next = 0;
            if (SettingsOwners.Source(_ids[at]) is { } src)
            {
                var o = src.Owner();
                _known[o.Id] = o;
                var i = _owners.FindIndex(x => x.Id == o.Id);
                if (i >= 0) _owners[i] = o;
            }
        }
        if (_owners is null)
        {
            foreach (var id in _ids)
                if (!_known.ContainsKey(id) && SettingsOwners.Source(id) is { } src)
                    _known[id] = src.Owner();
            _owners = _ids.Where(_known.ContainsKey).Select(id => _known[id]).ToList();
        }
        return _owners;
    }

    private void DrawDirectory(UiDraw ui, ShellPageContext ctx, UiTokens t)
    {
        var s = ctx.Scale;
        var c = ctx.Content;
        var pw = Math.Min(c.Width, DirectoryWidth * s);
        SettingsDraw.MoveTo(ui, c.X + (c.Width - pw) / 2, c.Y);
        if (!ui.BeginGamePanel("kiln.settings.directory", UiPanelStyle.Book, pw / s, c.Height / s)) return;
        var p = ui.Cursor;
        var inside = SettingsDraw.BeginInside(ui, "kiln.settings.directory.in", scroll: false);
        try
        {
            if (!inside) return;
            float px = p.WindowX, py = p.WindowY, pr = px + p.WindowWidth, pb = py + p.WindowHeight;
            SettingsDraw.Text(ui, t, px + 33 * s, py + 31 * s, KilnText.T("settingspage.title"), GameTextStyle.UiScreenTitle);

            var sortLeft = pr - 31 * s - _sort.Width(ui, s, pr - px - 62 * s);
            var wantSearch = ctx.WantsFocus("search");
            if (wantSearch) ui.FocusKeyboardHere();
            ui.PlaceNextWidget(px + 31 * s, py + 108 * s, sortLeft - ModListSort.Gap * s, py + 155 * s);
            if (ui.SearchField("##kiln.settings.search", ref _query, KilnText.T("settingspage.search"))) _list.ScrollToTop();
            var search = ui.LastWidget;
            if (search.Active) ctx.HoldKeys();
            if (search.Focused) ctx.Focused("search");

            var previous = _sort.Mode;
            _sort.Draw(ui, ctx, "##kiln.settings.sort", "settings.sort", sortLeft, py + 108 * s, pr - 31 * s, py + 155 * s);
            if (previous != _sort.Mode) _list.ScrollToTop();
            var (kiln, mods) = SettingsDirectory.Filter(Owners(ctx.NowMs), o => _search.Matches(o, _query));
            mods = _sort.Sort(mods, o => o.Name, o => o.ModId ?? o.Id, _sorted);  // sorted again only when the order may change
            // plate 02: the first group's caption 186 units under the panel's top, its rows 22 under the caption, the next caption
            // 24 under the rows
            float x0 = px + 34 * s, x1 = pr - 34 * s, y = py + 186 * s;
            var wanted = ctx.Nav.FocusWanted;
            var first = kiln.Count > 0 ? kiln[0].Id : mods.Count > 0 ? mods[0].Id : null;
            var defaultFocus = ctx.WantsDefaultFocus();
            if (kiln.Count + mods.Count == 0)
            {
                Empty(ui, ctx, t, x0, y + 40 * s, x1);
                return;
            }
            var g = Grow(t);
            _measure ??= (text, style, size) => _measureUi?.MeasureStyledText(text, style, size).Width ?? 0;
            _measureUi = ui;
            if (kiln.Count > 0)
            {
                // Kiln's owners as tiles on one line (two columns at least, so one left by a search keeps its size)
                SettingsDraw.Divider(ui, x0, y, KilnText.T("settingspage.group.kiln"), s);
                y += CaptionToRow * s;
                var columns = Math.Max(2, kiln.Count);
                var gap = KilnTileGap * s;
                var tw = (x1 - x0 - gap * (columns - 1)) / columns;
                var th = MathF.Round(KilnTile * s * g);
                for (var i = 0; i < kiln.Count; i++)
                {
                    var tx = MathF.Round(x0 + i * (tw + gap));
                    ui.PlaceNextWidget(tx, y, MathF.Round(tx + tw), y + th);
                    OwnerRow(ui, ctx, kiln[i], false, defaultFocus && kiln[i].Id == first, MathF.Round(tx + tw) - tx, tile: true);
                }
                y += th + KilnToMods * s;
            }
            if (mods.Count == 0) return;
            SettingsDraw.Divider(ui, x0, y, KilnText.T("settingspage.group.mods"), s);
            y += CaptionToRow * s;
            // a row asked for focus (Back from its form) that the list does not show: select it and bring it into view
            if (wanted is { Length: > 0 } && wanted.StartsWith("owner:", StringComparison.Ordinal))
            {
                var at = mods.ToList().FindIndex(o => RowKey(o.Id) == wanted);
                if (at >= 0 && !_list.FullyVisible.Contains(at))
                {
                    _list.Selected = at;
                    _list.Reveal();
                }
            }
            SettingsDraw.MoveTo(ui, x0, y);
            // a row that says which settings it was found by has a second line: the taller row of the Mods page while any does
            var found = SettingsDirectory.Term(_query).Length > 0 && mods.Any(o => _search.FoundBy(o, _query).Count > 0);
            var rowUnits = found ? Math.Max(ModRow * g, t.Metric(UiMetric.LibraryRow)) : ModRow * g;
            if (!ui.BeginChild("kiln.settings.mods", x1 - x0, Math.Max(rowUnits * s, pb - 20 * s - y), UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse))
            {
                ui.EndChild();
                return;
            }
            try
            {
                if (_list.Begin(ui, "kiln.settings.mods", mods.Count, rowUnits))
                {
                    // a row's width: as the list drew the last one (every row is as wide), before any the list's less its rail
                    // and padding (kiln.ui.widgets: the rail, 5 units to it, 5 at each end of a row)
                    var rowW = _modRowW > 0 ? _modRowW : x1 - x0 - (t.Metric(UiMetric.ScrollbarWidth) + 15) * s;
                    // the rows' icon slot at ModIcon units (kiln.ui.widgets' library row draws it at the theme's list-icon size)
                    using (ui.TokenOverride(OwnerIcons))
                        foreach (var i in _list.Visible)
                            OwnerRow(ui, ctx, mods[i], i == _list.Selected, defaultFocus && mods[i].Id == first, rowW, index: i);
                    _list.End();
                }
            }
            finally
            {
                ui.EndChild();
            }
        }
        finally
        {
            ui.EndChild();
            ui.EndGamePanel();
        }
    }

    private static readonly UiTokenOverride OwnerIcons = new UiTokenOverride().SetMetric(UiMetric.ListIcon, ModIcon);
    private static readonly UiNineSliceOptions StretchedIcon = new() { Stretch = true };

    // a text's width in pixels in a style at a size (0: the style's), as the directory's UiDraw measures it this frame
    private Func<string, GameTextStyle, float, float>? _measure;
    private UiDraw? _measureUi;
    private float _modRowW;  // a mod row's width as the list drew it last (pixels; 0: none drawn yet)

    /// <summary>What an owner's row says on its right: its setting count, or that it has a page or actions of its own.</summary>
    internal static string CountOf(SettingsOwner o) => o.Fields.Count > 0 ? KilnText.Plural("settingspage.count", o.Fields.Count)
        : KilnText.T(o.HasActions && !o.HasPage ? "settingspage.count_actions" : "settingspage.count_page");

    // kiln.ui.widgets' list row (widgets_list.cpp, widgets_state.h), UI units: the padding at each end, a tile's text-high icon
    // and the gap after it, a row's gap after its icon slot (ModIcon in a 2-unit frame), the chevron's column, the gap between
    // the columns on the right, a row's least badge and count columns, a badge's padding, glyph and gap around its words, the
    // size of a badge's words and of a tile's name
    internal const float LinePad = 13, TileIcon = 22, TileIconGap = 12, RowIconGap = 15, ChevronColumn = 24, ColumnGap = 12,
        BadgeColumn = 147, CountColumn = 54, BadgeChrome = 2 * 9 + 11 + 7, BadgeText = 17, TileText = 21;

    /// <summary>The second line of a row found through its settings (<see cref="SettingsDirectory.FoundBy"/>): their labels in
    /// <paramref name="width"/> pixels, as many as fit and then "…", measured as <see cref="FitLine"/> does (the row's room
    /// less the columns on its right, whether or not they are drawn: the line is the smaller one and never reaches them).</summary>
    internal static string FitFound(IReadOnlyList<string> labels, float width, float s,
        Func<string, GameTextStyle, float, float> measure)
    {
        var line = KilnText.T("settingspage.found", ("settings", string.Join(", ", labels)));
        var room = width - (LinePad + ModIcon + 4 + RowIconGap + LinePad + ChevronColumn + ColumnGap + 2 + CountColumn + ColumnGap + BadgeColumn + ColumnGap) * s;
        return TextFit.Ellipsize(line, Math.Max(0, room), text => measure(text, GameTextStyle.UiSecondary, 0));
    }

    /// <summary>What an owner's one line shows in <paramref name="width"/> pixels at <paramref name="s"/> pixels per unit and the
    /// player's <paramref name="textScale"/> (kiln.ui.widgets' row cuts its name off where the columns on its right begin): the
    /// name whole with its setting count when both fit; else the count goes (the form shows it) and a name still too long ends
    /// in "…". <paramref name="icon"/>: a tile has its picture (a tile without one has no icon space); <paramref
    /// name="measure"/>: a text's width in pixels in a style at a size (0: the style's at the text scale; a size given is
    /// measured as given, while the widget draws its sizes at the text scale).</summary>
    internal static (string Title, string? Count) FitLine(string name, string count, string? badge, bool tile, bool icon, float width,
        float s, float textScale, Func<string, GameTextStyle, float, float> measure)
    {
        var ts = textScale > 0 ? textScale : 1;
        var left = LinePad + (tile ? icon ? TileIcon + TileIconGap : 0 : ModIcon + 4 + RowIconGap);
        // the right end, and two units for the row's rounding of its places
        var room = width - (left + LinePad + ChevronColumn + ColumnGap + 2) * s;
        if (badge is { Length: > 0 })
            room -= Math.Max(MathF.Round(BadgeChrome * s + measure(badge, GameTextStyle.UiControl, BadgeText * ts)), tile ? 0 : BadgeColumn * s) +
                    ColumnGap * s;
        var style = tile ? GameTextStyle.UiControl : GameTextStyle.UiListName;
        var size = tile ? TileText * ts : 0;
        float Name(string text) => measure(text, style, size);
        var countW = Math.Max(measure(count, GameTextStyle.UiSecondary, 0), tile ? 0 : CountColumn * s) + ColumnGap * s;
        if (Name(name) <= room - countW) return (name, count);
        return (TextFit.Ellipsize(name, Math.Max(0, room), Name), null);
    }

    // An owner's one-line row in the mod list (index: its place there), or a Kiln owner's tile (a compact boxed row with its
    // icon at text height), width pixels wide: the name, the setting count on the right, its Modified / Needs restart badge, the
    // chevron.
    private void OwnerRow(UiDraw ui, ShellPageContext ctx, SettingsOwner o, bool selected, bool defaultFocus, float width, int index = -1,
        bool tile = false)
    {
        var key = RowKey(o.Id);
        if (ctx.WantsFocus(key) || defaultFocus) ui.FocusKeyboardHere();
        var marker = o.Marker;
        var badge = marker switch
        {
            SettingsMarker.NeedsRestart => KilnText.T("settingspage.marker.restart"),
            SettingsMarker.Modified => KilnText.T("settingspage.marker.modified"),
            _ => null,
        };
        var icon = SettingsIcons.Of(o);
        var s = ctx.Scale;
        var t = UiGameLook.Tokens;
        var (title, count) = _measure is { } m ? FitLine(o.Name, CountOf(o), badge, tile, icon is not null, width, s, t.TextScale, m) : (o.Name, CountOf(o));
        var found = !tile && _measure is not null ? _search.FoundBy(o, _query) : [];
        var row = new UiRowContent
        {
            Title = title,
            Subtitle = found.Count > 0 ? FitFound(found, width, s, _measure!) : null,
            Trailing = count,
            SmallIcon = tile,
            Badge = badge,
            Tone = marker == SettingsMarker.NeedsRestart ? UiTone.Warn : UiTone.Info,
            Icon = icon,
            Chevron = true,
        };
        var clicked = ui.ListRow("##" + key, row, new UiWidgetOptions { Selected = selected });
        var st = ui.LastWidget;
        if (index >= 0 && st.MaxX > st.MinX) _modRowW = st.MaxX - st.MinX;
        if (row.Icon is null && !tile && st.MaxY > st.MinY)
        {
            // no picture (this game build lacks the art, it did not load): Kiln's glyph in the row's icon slot (kiln.ui.widgets'
            // list row: 13 units in, the ModIcon slot in a 2-unit frame centred on the row); a tile without its picture has no
            // icon space (its name starts there), so it shows its name alone
            float box = (ModIcon + 4) * s, inset = 5 * s, bx = st.MinX + LinePad * s, by = (st.MinY + st.MaxY - box) / 2;
            SettingsIcons.Fallback(ui, o, bx + inset, by + inset, bx + box - inset, by + box - inset, t[UiToken.CaptionGold]);
        }
        if (tile && o.Kind == SettingsOwnerKind.Graphics && row.Icon is { } cog && st.Focused && ctx.NavVisible && cog.Width > 0 && cog.Height > 0)
        {
            // the game's cogwheel is a white mask: on the focused tile's cream fill it is drawn again over itself in the focus ink
            // (kiln.ui.widgets' tile: TileIcon units, LinePad in, centred on the row, fitted as the widget fits it)
            float box = TileIcon * s, k = Math.Min(box / cog.Width, box / cog.Height), w = cog.Width * k, h = cog.Height * k;
            float cx = st.MinX + LinePad * s + box / 2, cy = (st.MinY + st.MaxY) / 2;
            float ix = MathF.Round(cx - w / 2), iy = MathF.Round(cy - h / 2);
            ui.NineSliceImage(cog, ix, iy, ix + MathF.Round(w), iy + MathF.Round(h), StretchedIcon, t[UiToken.FocusInk]);
        }
        if (st.Focused) ctx.Focused(key);
        if (!clicked) return;
        if (index >= 0) _list.Selected = index;
        ctx.Focused(key);  // Back from the form focuses this row again
        _carried = SettingsDirectory.CarriesTerm(o, _query) ? SettingsDirectory.Term(_query) : null;
        ctx.Push("owner:" + o.Id);
        UiGameLook.PlaySound(UiSound.Open);
    }

    private void Empty(UiDraw ui, ShellPageContext ctx, UiTokens t, float x0, float y, float x1)
    {
        var s = ctx.Scale;
        var cx = (x0 + x1) / 2;
        SettingsDraw.Text(ui, t, cx, y, KilnText.T("settingspage.empty.title"), GameTextStyle.UiSubsection, align: TextAlign.Center);
        SettingsDraw.Text(ui, t, cx, y + 44 * s, KilnText.T("settingspage.empty.hint"), GameTextStyle.UiBody, UiToken.Sub, TextAlign.Center);
        SettingsDraw.MoveTo(ui, cx - 100 * s, y + 92 * s);
        if (ui.ActionButton(KilnText.T("settingspage.empty.clear"), UiButtonKind.Secondary, new UiWidgetOptions { Width = 200 }))
        {
            _query = "";
            _list.ScrollToTop();
            ctx.Focused("search");
        }
    }

    // ---- an owner's form (plates 16, 17) ----

    private (long Changes, long Saves, long Configs, int Text, long Locales) FormStamp() =>
        (_target.Revision, ConfigScreens.Revision, Config.ChangeRevision, KilnText.Generation, ModLocale.Revision);

    /// <summary>The open form's owner: read again <see cref="FormRefreshMs"/> after the last read, and at once after a change made
    /// through the page, an edit the tick saved or refused (its value, its reason), a language switch or a locale reload.</summary>
    internal SettingsOwner FormOwner(ISettingsSource src, double nowMs)
    {
        var seen = FormStamp();
        if (_form is null || seen != _formSeen || nowMs - _formAt >= FormRefreshMs || nowMs < _formAt)
        {
            _form = src.Owner();
            _formPlan = SettingsEditor.ResetPlan(_form.Fields);
            _formAt = nowMs;
            _formSeen = seen;
        }
        return _form;
    }

    private void DrawForm(UiDraw ui, ShellPageContext ctx, UiTokens t, string id, ISettingsSource src)
    {
        var owner = FormOwner(src, ctx.NowMs);
        var s = ctx.Scale;
        var c = ctx.Content;
        var gutter = t.Metric(UiMetric.Gutter) * s;
        var formW = MathF.Round((c.Width - gutter) * FormShare);
        if (_inspected is null || owner.Fields.All(f => f.Key != _inspected)) _inspected = owner.Fields.Count > 0 ? owner.Fields[0].Key : null;

        _popupField = _popupChoice = null;
        _tileField = _tileChoice = null;
        SettingsDraw.MoveTo(ui, c.X, c.Y);
        if (ui.BeginGamePanel("kiln.settings.form", UiPanelStyle.Book, formW / s, c.Height / s))
        {
            var p = ui.Cursor;
            var inside = SettingsDraw.BeginInside(ui, "kiln.settings.form.in", scroll: false);
            try
            {
                if (inside)
                    using (ui.Id("kiln.settings.form." + id))
                        if (ItemsField(owner) is { Items: { } items } itemsField) ItemsPanel(ui, ctx, t, owner, itemsField, items, p);
                        else FormPanel(ui, ctx, t, owner, src, p);
            }
            finally
            {
                ui.EndChild();
                ui.EndGamePanel();
            }
        }
        // If a control committed a change this frame (e.g. confirming a dropdown or tile choice), refresh the owner snapshot
        // before drawing the inspector so the preview and Current value reflect the new choice on the same frame without flashing.
        if (FormStamp() != _formSeen) owner = FormOwner(src, ctx.NowMs);
        var field = owner.Fields.FirstOrDefault(f => f.Key == _inspected) is { } explained ? Dressed(owner, explained, out _) : null;
        var highlighted = field is not null ? HighlightedChoiceFor(field.Key) : null;
        SettingsDraw.MoveTo(ui, c.X + formW + gutter, c.Y);
        _inspector.Draw(ui, ctx, t, owner, field, field is null ? null : _editor.Shown(owner.Id, field), (key, value) =>
        {
            if (owner.Fields.FirstOrDefault(f => f.Key == key) is { } f) _editor.Change(_target, owner.Id, f, value, false, ctx.NowMs);
        }, src.Typed, (c.Width - formW - gutter) / s, c.Height / s, highlighted);
    }

    private void FormPanel(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, ISettingsSource src, UiCursor p)
    {
        var s = ctx.Scale;
        float px = p.WindowX, py = p.WindowY, pr = px + p.WindowWidth, pb = py + p.WindowHeight;
        if (Header(ui, ctx, t, owner.Name, p, KilnText.T("settingspage.title_short"))) ctx.PopToRoot();

        // the search over this owner's settings (the directory's box, built the same: Ctrl+F and Y / Triangle focus it, Esc clears
        // a term and then leaves the box, the shell's keys wait while it has the keyboard), between the title and the fields
        var hasFields = owner.Fields.Count > 0;
        var inSearch = false;
        var drop = (Grow(t) - 1) * TitleGrow;  // the title over it is centred on its place and grows with the player's text
        if (hasFields)
        {
            ui.PlaceNextWidget(px + 31 * s, py + (FormSearchTop + drop) * s, pr - 31 * s, py + (FormSearchTop + drop + 47) * s);
            ui.SearchField("##kiln.settings.form.search", ref _formTerm, KilnText.T("settingspage.form_search"));
            var search = ui.LastWidget;
            if (search.Active) ctx.HoldKeys();
            inSearch = search.Focused;
        }
        if (SettingsDirectory.Term(_formTerm) is var term && term != _shownTerm) TermChanged(owner.Id, term);
        // the settings the term leaves; the inspected one stays one of them (else the one it is under, or the first shown)
        var shown = Visible(owner, Shown(owner.Fields, term), term, ctx);
        if (_inspected is null || shown.All(f => f.Key != _inspected))
            _inspected = (term.Length == 0 ? VisibleController(_inspected) : null) ?? (shown.Count > 0 ? shown[0].Key : null);
        // the box is remembered as the setting explained beside it (as the Mods page's search is as its list): the menu opened
        // again on the box itself would start typing
        if (inSearch) ctx.Focused(_inspected is { } at ? FocusKeyOf(owner, shown, at, term.Length > 0) : "back");

        // the fields, in a region of their own that scrolls; the bar stays under it, a row taller for each row its buttons
        // (or its question's words) wrap onto on a narrow form
        var bar = BarLayout(ui, t, owner, px, pr, s);
        var barY = pb - (BarHeight + (bar.Rows - 1) * BarRow) * s;
        var bodyY = py + (hasFields ? FormSearchBody + drop : FormBody) * s;
        SettingsDraw.MoveTo(ui, px + 20 * s, bodyY);
        if (ui.BeginChild("kiln.settings.body", pr - px - 40 * s, Math.Max(FieldRow * s, barY - 4 * s - bodyY), UiChildFlags.NavFlattened,
                UiWindowFlags.NoBackground))
        {
            try
            {
                Body(ui, ctx, t, owner, shown, src);
            }
            finally
            {
                ui.EndChild();
            }
        }
        Bar(ui, ctx, t, owner, px, pr, barY, bar);
    }

    private IReadOnlyList<SettingField> Shown(IReadOnlyList<SettingField> fields, string term)
    {
        if (ReferenceEquals(_shown.Of, fields) && _shown.Term == term) return _shown.Fields;
        var shown = SettingsDirectory.MatchingFields(fields, term);
        Dictionary<string, string>? names = null;
        if (term.Length > 0)
            foreach (var f in shown)
                if (SettingsDirectory.KeyHit(f, term) is { } name) (names ??= new(StringComparer.Ordinal))[f.Key] = name;
        _shown = (fields, term, shown, names);
        return shown;
    }

    // A form's head: "‹ Settings" back to the directory (Back does the same), then the owner's name as the title
    private static bool Header(UiDraw ui, ShellPageContext ctx, UiTokens t, string name, UiCursor p, string backTo)
    {
        var s = ctx.Scale;
        float px = p.WindowX, py = p.WindowY;
        var back = "‹  " + SettingsDraw.Fit(ui, backTo, GameTextStyle.UiControl, p.WindowWidth - 100 * s);
        var (bw, bh) = SettingsDraw.Measure(ui, t, back, GameTextStyle.UiControl);
        if (ctx.WantsFocus("back")) ui.FocusKeyboardHere();
        SettingsDraw.MoveTo(ui, px + 24 * s, py + 39 * s - bh / 2 - 4 * s);
        var pressed = ui.Selectable("##kiln.settings.back", false, bw + 16 * s, bh + 8 * s);
        if (pressed) UiGameLook.PlaySound(UiSound.Back);
        var backItem = ui.LastItem;
        if (backItem.Focused) ctx.Focused("back");
        SettingsDraw.Text(ui, t, px + 32 * s, py + 39 * s - bh / 2, back, GameTextStyle.UiControl, backItem.Hovered ? UiToken.Ink : UiToken.CaptionGold);
        // plates 16 and 17: the title's middle 91 units under the panel's top; a name too long for the panel is smaller, then cut
        var room = p.WindowWidth - 2 * 33 * s;
        var full = t.TypeOf(GameTextStyle.UiScreenTitle).Size;
        var size = TextFit.SizeFor(ui.MeasureStyledText(name, GameTextStyle.UiScreenTitle).Width, room, full, 26);
        using (ui.TokenOverride(UiKit.Sized(t, GameTextStyle.UiScreenTitle, size)))
        {
            var th = ui.MeasureStyledText(name, GameTextStyle.UiScreenTitle).Height;
            SettingsDraw.Text(ui, t, px + 33 * s, py + 91 * s - th / 2, SettingsDraw.Fit(ui, name, GameTextStyle.UiScreenTitle, room), GameTextStyle.UiScreenTitle);
        }
        return pressed;
    }

    // An owner's form that threw while it was drawn (a mod's settings of a shape the form mishandles, the player's report of
    // 0.2.0-dev.32.10: the page went to the old page for the session, and every mod's Settings showed Kiln's): logged once per
    // owner, and its note shows in place of the form (DrawFailed) until it is opened again (Retry). Every other owner, the
    // directory and the rest of the menu stay as they are. What was begun is ended by the form's own finally blocks.
    private void FormFailed(string route, string id, Exception e)
    {
        _failed = route;
        _form = null;
        ClearTransientChoice();
        _inspector.ReleasePreviews();
        if (_failedSaid.Add(id))
            UiEngine.Log(LogLevel.Error, $"the Kiln menu's Settings form of '{id}' threw and shows a note in its place until it is opened again (said once): {e}");
    }

    // a form that threw is read and drawn again: another selection, Settings again from the Mods page, the menu opened again
    private void Retry()
    {
        if (_failed is null) return;
        _failed = null;
        _form = null;
    }

    // A form that threw (FormFailed): its panel with the way back and the owner's name, and what happened, in words
    private void DrawFailed(UiDraw ui, ShellPageContext ctx, UiTokens t, string id)
    {
        var s = ctx.Scale;
        var c = ctx.Content;
        SettingsDraw.MoveTo(ui, c.X, c.Y);
        if (!ui.BeginGamePanel("kiln.settings.form", UiPanelStyle.Book, c.Width / s, c.Height / s)) return;
        var p = ui.Cursor;
        var inside = SettingsDraw.BeginInside(ui, "kiln.settings.form.in", scroll: false);
        try
        {
            if (!inside) return;
            var name = _known.TryGetValue(id, out var known) ? known.Name
                : SettingsOwners.ModName(id.StartsWith("mod:", StringComparison.Ordinal) ? id[4..] : id);
            if (Header(ui, ctx, t, name, p, KilnText.T("settingspage.title_short"))) ctx.PopToRoot();
            SettingsDraw.Paragraph(ui, t, KilnText.T("settingspage.form_failed"), GameTextStyle.UiBody, UiToken.Sub, p.WindowX + 33 * s,
                p.WindowY + 137 * s, p.WindowWidth - 66 * s, s);
        }
        finally
        {
            ui.EndChild();
            ui.EndGamePanel();
        }
    }

    // The form's rows, laid out by hand from the region's top (Dear ImGui's item spacing would add 8 units between rows): a
    // group's caption, then its rows (48 units for one line, see FieldRowUnits); the mod's own pages, its action rows, a note
    // block; a last item makes the region as tall as what it holds, so it scrolls.
    private void Body(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, IReadOnlyList<SettingField> shown, ISettingsSource src)
    {
        var s = ctx.Scale;
        var b = ui.Cursor;
        var pad = 12 * s;  // the inspected band reaches this far past the text (style.css .fieldwrap)
        float x0 = b.ScreenX + pad, xEnd = b.WindowX + b.WindowWidth - pad;
        var x1 = xEnd - (b.ScrollMaxY > 0 ? ScrollGutter * s : 0);
        var tileRow = (xEnd - ScrollGutter * s - x0) / s;  // tiles: never with last frame's scroll range (ScrollGutter)
        float clipY0 = b.WindowY, clipY1 = b.WindowY + b.WindowHeight;
        var pointer = ui.Pointer;
        var pointerIn = pointer is { } pp && pp.X >= b.WindowX && pp.X < b.WindowX + b.WindowWidth && pp.Y >= clipY0 && pp.Y < clipY1;
        var pointerMoved = pointer is { } curPtr && _lastTilePointer is { } prevPtr && (curPtr.X != prevPtr.X || curPtr.Y != prevPtr.Y);
        if (!pointerMoved && UiWidgets.Input is { Live: true, PointerMoved: true }) pointerMoved = true;
        if (ctx.Nav.IsOpen) _lastTilePointer = pointer;
        _popupField = _popupChoice = null;
        _tileField = _tileChoice = null;
        _frameTileFocus = _frameTileHover = default;
        _frameTileClicked = null;
        var first = true;
        string? focusedNow = null, hoveredNow = null, captionNow = null;
        var defaultFocus = ctx.WantsDefaultFocus();
        var searching = SettingsDirectory.Term(_formTerm).Length > 0;
        // rows a screen or more away from the region's view are laid out, not drawn (a form of hundreds of settings): the
        // controller's and the keys' focus moves through the rows drawn, which reach a screen past each edge
        var groups = Groups(owner, shown);
        var wanted = ctx.Nav.FocusWanted;
        string? redirect = null;
        if (!searching && ctx.Nav.IsOpen)
        {
            redirect = VisibleController(wanted is not null && wanted.StartsWith("field:", StringComparison.Ordinal) ? wanted[6..] : _lastFocus);
            // A file edit can hide the whole section while its caption has keyboard or controller focus.
            if (wanted is null && _lastCaption is not null && !HasCaption(groups, _lastCaption))
            {
                redirect = VisibleController(_lastCaptionField);
                defaultFocus = redirect is null;
            }
            if (redirect is not null)
            {
                if (wanted is not null) ctx.WantsFocus(wanted);
                wanted = null;
                defaultFocus = false;
                ctx.Focused(FieldKey(redirect));
                _inspected = _reveal = redirect;
            }
        }
        if (wanted is { Length: > 6 } && wanted.StartsWith("field:", StringComparison.Ordinal))
        {
            var wantedField = wanted[6..];
            if (shown.All(f => f.Key != wantedField))
            {
                ctx.WantsFocus(wanted);  // consume stale focus target for a field that no longer exists
                wanted = null;
                defaultFocus = true;
            }
        }
        if (wanted is not null && wanted.StartsWith(SectionPrefix, StringComparison.Ordinal) && (searching || !HasCaption(groups, wanted)))
        {
            ctx.WantsFocus(wanted);  // a section that is gone, or that a search shows open
            wanted = null;
            defaultFocus = true;
        }
        if (!searching)
        {
            if (wanted is not null && wanted.StartsWith("field:", StringComparison.Ordinal) && OpenSectionOf(owner.Id, groups, shown, wanted[6..]))
                _inspected = _reveal = wanted[6..];
            OpenSectionOf(owner.Id, groups, shown, _reveal);
            if (OpenSectionOf(owner.Id, groups, shown, _openFor)) _reveal = _openFor;
        }
        _openFor = null;
        // the first control: the first setting to change in a section that is open, else the first caption
        string? firstEditable = null, firstCaption = null;
        if (defaultFocus)
            foreach (var group in groups)
            {
                if (group.Closes && !searching) firstCaption ??= group.FocusKey;
                if (IsOpen(owner.Id, group, searching))
                    for (var i = group.Start; firstEditable is null && i < group.End; i++)
                        if (shown[i].Editable) firstEditable = shown[i].Key;
            }
        var g = Grow(t);  // the player's text scale above 1: rows and captions grow with their text
        var pending = _pendingScroll is { } ps && ps.OwnerId == owner.Id ? ps : (PendingScroll?)null;
        float bandY0 = clipY0 - (clipY1 - clipY0), bandY1 = clipY1 + (clipY1 - clipY0);
        if (pending is { } pScroll && clipY1 > clipY0)
        {
            var estPx = RestoreScrollPixels(pScroll.ScrollUnits, pScroll.Grow, s, g, float.MaxValue);
            var delta = estPx - b.ScrollY;
            bandY0 = Math.Min(bandY0, clipY0 + delta - (clipY1 - clipY0));
            bandY1 = Math.Max(bandY1, clipY1 + delta + (clipY1 - clipY0));
        }
        var focusRequested = false;
        (float Top, float Height)? revealed = null;
        float? focusedTop = null;
        float anchorShift = 0;
        var y = b.ScreenY;
        var focusCaption = _focusCaption;
        _focusCaption = null;
        var arrowTurned = _arrowTurned;
        _arrowTurned = false;
        foreach (var group in groups)
        {
            var isOpen = IsOpen(owner.Id, group, searching);
            if (group.Caption is { } sec)
            {
                // plate 16: the first caption's middle 14 units under the region's top, a later one 25 under the row before
                var cy = y + (first ? 14 : 25) * s * g;
                if (group.Closes && !searching)
                {
                    var asked = ctx.WantsFocus(group.FocusKey) || group.FocusKey == focusCaption ||
                        defaultFocus && firstEditable is null && firstCaption == group.FocusKey;
                    if (asked || group.FocusKey == _lastCaption || cy >= bandY0 && cy <= bandY1)
                    {
                        if (CaptionDraw(ui, ctx, t, owner, shown, group, isOpen, x0, x1, cy, asked))
                        {
                            captionNow = group.FocusKey;
                            if (ctx.Nav.IsOpen) _lastCaptionField = shown[group.Start].Key;
                        }
                        if (isOpen) isOpen = IsOpen(owner.Id, group, searching);
                        focusRequested |= asked;
                    }
                }
                else if (cy >= bandY0 && cy <= bandY1) SettingsDraw.Divider(ui, x0, cy, SettingsDraw.Fit(ui, sec, GameTextStyle.UiCaption, x1 - x0), s);
                y = cy + CaptionToField * s * g;
                if (isOpen && shown[group.Start].SectionDescription is { Length: > 0 } description)
                    y = SettingsDraw.Paragraph(ui, t, description, GameTextStyle.UiSecondary, UiToken.Sub, x0, y, x1 - x0, s) + 4 * s;
            }
            first = false;
            if (!isOpen) continue;
            for (var index = group.Start; index < group.End; index++)
            {
                var f = shown[index];
                var place = index < _places.Count ? _places[index] : default;
                var inset = _tree.Any ? ArrowColumn + place.Depth * TreeIndent : 0;
                var nameX = x0 + inset * s;
                var tiles = SettingTiles.Of(f, tileRow - inset);
                var second = RowNote(f, _editor.Shown(owner.Id, f), tiles) is not null || RestartBadge(ui, f, tiles, nameX, x1, s) is { Beside: false };
                var contentH = FieldRowUnits(second, false, tiles?.Height ?? 0, g) * s;
                var rowH = contentH + (f.Error is not null ? ErrorLine * s * g : 0);
                if (f.Key == _reveal) revealed = (y - b.ScreenY, rowH);
                var keep = y + rowH >= bandY0 && y <= bandY1 || f.Key == _inspected || f.Key == _lastFocus ||
                           defaultFocus && f.Key == firstEditable || f.Key == redirect ||
                           wanted is { } w && w.Length == f.Key.Length + 6 && w.StartsWith("field:", StringComparison.Ordinal) &&
                           w.EndsWith(f.Key, StringComparison.Ordinal) || _editor.Holding(owner.Id, f.Key);
                if (!keep)
                {
                    y += rowH;
                    continue;
                }
                if (f.Key == _inspected)
                {
                    ui.DrawRect(UiLayer.Window, x0 - pad, y, x1 + pad, y + rowH, t[UiToken.Selected]);
                    ui.DrawRect(UiLayer.Window, x0 - pad, y, x0 - pad + 2 * s, y + rowH, t[UiToken.SelectedBar]);
                }
                ui.DrawRect(UiLayer.Window, x0, y + rowH - 1, x1, y + rowH, t[UiToken.Rule].WithAlpha(136));
                var (focused, hovered, rowFocusReq) = FieldRowDraw(ui, ctx, t, owner, f, tiles, place, nameX, y, x1, contentH,
                    defaultFocus && f.Key == firstEditable || f.Key == redirect);
                focusRequested |= rowFocusReq;
                if (rowFocusReq) _askedFocus = f.Key;
                if (focused || f.Key == redirect)
                {
                    focusedNow = f.Key;
                    focusedTop = y - b.ScreenY;
                    // Inserting rows before a focused controller moves its content coordinates. Offset just that
                    // movement, leaving manual scrolling and search/restore requests in control.
                    if (!searching && !arrowTurned && _fieldMap.ByPath is not null && _lastFocus == f.Key && _focusedTop is { } previous)
                        anchorShift = focusedTop.Value - previous;
                }
                if (hovered || pointerIn && pointer is { } q && q.Y >= y && q.Y < y + rowH) hoveredNow = f.Key;
                y += rowH;
            }
        }
        if (ctx.Nav.IsOpen) _lastCaption = captionNow;
        // the inspector follows the last move: the focus moving to a field, or the pointer coming onto a row; while reopening
        // or settling a restored scroll, keep the remembered selection instead of letting a stationary pointer overwrite it;
        // closing-fade frames never mutate selection or hover/focus tracking
        if (ctx.Nav.IsOpen)
        {
            if (_popupField is not null)
            {
                // Keep the inspector pinned to the open drop-down while browsing its pop-up so rows behind the pop-up
                // never steal selection when moving the pointer over choices.
                _inspected = _popupField;
                _tileField = _tileChoice = null;
                _tileBrowse.Reset();
            }
            else
            {
                var tileFocusMoved = _frameTileFocus.Field is not null && _frameTileFocus != _lastTileFocus;
                if (!_enteringForm && (focusedNow is not null && focusedNow != _lastFocus || tileFocusMoved))
                {
                    var nextFocus = tileFocusMoved ? _frameTileFocus.Field! : focusedNow!;
                    _inspected = nextFocus;
                    if (searching && (nextFocus != _askedFocus || tileFocusMoved && string.Equals(_lastTileFocus.Field, nextFocus, StringComparison.Ordinal)))
                        _picked = nextFocus;
                }
                else if (!_enteringForm && pending is null && hoveredNow is not null && hoveredNow != _lastHover)
                    _inspected = hoveredNow;

                if (_inspected is { } inspKey &&
                    shown.FirstOrDefault(x => x.Key == inspKey) is { Kind: SettingControl.Choice, Editable: true } inspField &&
                    !string.Equals(_frameTileClicked, inspKey, StringComparison.Ordinal))
                {
                    var fIdx = string.Equals(_frameTileFocus.Field, inspKey, StringComparison.Ordinal) ? _frameTileFocus.Index : -1;
                    var hIdx = string.Equals(_frameTileHover.Field, inspKey, StringComparison.Ordinal) ? _frameTileHover.Index : -1;
                    if (fIdx >= 0 || hIdx >= 0)
                    {
                        var hi = _tileBrowse.Step(inspKey, hIdx, fIdx, pointerMoved, inspField.Choices.Count);
                        if (hi >= 0 && hi < inspField.Choices.Count)
                        {
                            _tileField = inspKey;
                            _tileChoice = inspField.Choices[hi].Value;
                        }
                        else _tileField = _tileChoice = null;
                    }
                    else
                    {
                        _tileField = _tileChoice = null;
                        _tileBrowse.Reset();
                    }
                }
                else
                {
                    _tileField = _tileChoice = null;
                    _tileBrowse.Reset();
                }
            }
            _lastFocus = focusedNow;
            _focusedTop = searching ? null : focusedTop;
            _lastHover = hoveredNow;
            _lastTileFocus = _frameTileFocus;
            _enteringForm = false;
        }

        var rowsEnd = y;
        // the mod's own pages, drawn by the mod (in the game look's colours, font and frame), flowing from here; while a term is set
        // they and the notes under them hide (a page of the mod's own drawing cannot be searched), the action rows stay where one
        // of their words has the term
        if (!searching && owner.HasPage && owner.ModId is { } pageMod)
        {
            SettingsDraw.MoveTo(ui, x0, y + 24 * s);
            using (ui.TokenLook()) UiEngine.DrawConfigPages(ui, pageMod);
            y = ui.Cursor.ScreenY;
        }
        if (owner.Kind == SettingsOwnerKind.Mod && owner.ModId is { } mod)
            y = Actions(ui, ctx, t, owner, mod, x0, x1, y, SettingsDirectory.Term(_formTerm));
        else if (owner.Kind == SettingsOwnerKind.Kiln && (!searching || SettingsDirectory.ActionsMatch(
                     KilnText.T("settingspage.hud.caption"), [KilnText.T("settingspage.hud.button")], _formTerm)))
            y = HudRow(ui, ctx, t, x0, x1, y);
        if (searching && shown.Count == 0 && y == rowsEnd)  // (no row of buttons has the term either)
            y = SettingsDraw.Paragraph(ui, t, KilnText.T("settingspage.form_none", ("term", SettingsDirectory.Term(_formTerm))),
                GameTextStyle.UiBody, UiToken.Sub, x0, y + 24 * s, x1 - x0, s);
        if (!searching && src.Notes() is { Count: > 0 } notes)
        {
            var cy = y + 40 * s;
            SettingsDraw.Divider(ui, x0, cy, KilnText.T("settingspage.now"), s);
            y = cy + 22 * s;
            foreach (var line in notes) y = SettingsDraw.Paragraph(ui, t, line, GameTextStyle.UiSecondary, UiToken.Sub, x0, y, x1 - x0, s);
        }
        SettingsDraw.MoveTo(ui, x0, y);
        ui.Space(1, 16 * s);  // the region's content ends here

        if (!ctx.Nav.IsOpen) return;
        var scale = s > 0 ? s : 1f;
        var viewH = b.WindowHeight > 0 ? b.WindowHeight : b.AvailHeight;
        var layoutMax = viewH > 0 ? Math.Max(0f, y + 16 * s - (b.ScreenY - b.Y) - viewH) : 0f;
        var maxScrollPx = viewH > 0 ? Math.Max(layoutMax, owner.HasPage ? b.ScrollMaxY : 0f) : Math.Max(0f, b.ScrollMaxY);
        // the match the player went to, in the whole form again: in view, whatever scroll is restored
        _reveal = null;
        if (pending is null && revealed is null && Math.Abs(anchorShift) >= 0.5f)
            pending = new PendingScroll(owner.Id, (b.ScrollY + anchorShift) / scale, g, 2, false);
        if (revealed is { } row && viewH > 0)
        {
            var from = pending is { } p0 ? RestoreScrollPixels(p0.ScrollUnits, p0.Grow, scale, g, maxScrollPx) : b.ScrollY;
            if (row.Top < from || row.Top + row.Height > from + viewH)
                pending = new PendingScroll(owner.Id, Math.Max(0f, row.Top - (viewH - row.Height) / 2) / scale, g, ScrollRestoreFrames, false);
        }
        if (pending is { } restore)
        {
            var targetPx = RestoreScrollPixels(restore.ScrollUnits, restore.Grow, scale, g, maxScrollPx);
            var needScroll = focusRequested || restore.ForceNextFrame || Math.Abs(b.ScrollY - targetPx) >= 0.5f;
            if (needScroll) ScrollTo(ui, b, targetPx, viewH);
            if (focusRequested)
            {
                // SetKeyboardFocusHere on an appearing window queues AlwaysCenterY scroll for the next frame; keep asserting
                _pendingScroll = restore with { FramesLeft = Math.Max(restore.FramesLeft - 1, 2), ForceNextFrame = true };
            }
            else if (restore.ForceNextFrame)
            {
                _pendingScroll = restore with { FramesLeft = Math.Max(restore.FramesLeft - 1, 1), ForceNextFrame = false };
            }
            else if (!needScroll || restore.FramesLeft <= 1)
            {
                _pendingScroll = null;
                RememberView(owner.Id, targetPx / scale, g);
            }
            else
            {
                _pendingScroll = restore with { FramesLeft = restore.FramesLeft - 1, ForceNextFrame = false };
            }
            return;
        }
        var clampedScroll = Math.Clamp(b.ScrollY, 0f, Math.Max(0f, maxScrollPx));
        RememberView(owner.Id, clampedScroll / scale, g);
    }

    // the form's view for the next visit: its scroll and inspected setting; while a term filters the form both are the filtered
    // list's, and what was kept stays (leaving the form and closing the menu save the setting: Draw, Hidden)
    private void RememberView(string ownerId, float scrollUnits, float grow)
    {
        if (SettingsDirectory.Term(_formTerm).Length == 0) RememberOwner(ownerId, new OwnerViewState(_inspected, scrollUnits, grow, HasScroll: true));
    }

    private static void ScrollTo(UiDraw ui, UiCursor b, float targetPx, float viewH)
    {
        if (targetPx <= 0.5f)
        {
            ui.SetCursor(b.X, 0f);
            ui.Space(1, 1);
            ui.ScrollHere(0f);
            return;
        }
        ui.SetCursor(b.X, ScrollRailMath.AnchorY(targetPx, viewH));
        ui.Space(1, 1);
        ui.ScrollHere(0.5f);
    }

    /// <summary>A field's row height in UI units (pixels at 1 px per unit): one compact line (<see cref="FieldRow"/>), or
    /// <see cref="NoteRow"/> with a second line under the name (<paramref name="note"/>: a note, or the Needs restart badge
    /// when it does not fit beside the name), at least its tiles' block (<paramref name="tileUnits"/>, 0 for none)
    /// and a margin over and under it, plus an error's line under it. The text's lines grow with the player's text scale
    /// (<paramref name="grow"/>, <see cref="Grow"/>); the tiles keep their size.</summary>
    internal static float FieldRowUnits(bool note, bool error, float tileUnits, float grow = 1) =>
        Math.Max((note ? NoteRow : FieldRow) * grow, tileUnits > 0 ? tileUnits + 2 * TileMargin : 0) + (error ? ErrorLine * grow : 0);

    /// <summary>The smaller second line under a field's name, or null for a one-line row: why it is locked, that a change
    /// applies at the next launch, and for swatches or item slots (lane C6, plate 16) the chosen option's name first. Needs
    /// restart (a change waiting for the next launch) is a badge beside the name (<see cref="RestartBadge"/>), not a note.</summary>
    internal static string? NoteOf(SettingField f, object? shown, SettingTileLayout? tiles)
    {
        string? note = f.Locked ?? (f.Error is null && f.RequiresRestart && !f.RestartPending ? KilnText.T("settingspage.applies_next") : null);
        if (tiles is not null && f.ChoiceIndex(shown) is var chosen and >= 0)
            note = note is null ? f.Choices[chosen].Label : f.Choices[chosen].Label + " · " + note;
        return note;
    }

    // The second line of a row: the setting's name in the mod's file first where only that has the form's term (else nothing on
    // the row says why it is there), then its note
    internal string? RowNote(SettingField f, object? shown, SettingTileLayout? tiles)
    {
        var note = NoteOf(f, shown, tiles);
        if (_shown.Names is not { } names || !names.TryGetValue(f.Key, out var name)) return note;
        return note is null ? name : name + " · " + note;
    }

    /// <summary>Whether a Needs restart badge <paramref name="badge"/> wide goes beside a name <paramref name="label"/> wide in
    /// the <paramref name="room"/> left of the picker (pixels, <paramref name="gap"/> between them): when the whole name fits
    /// beside it, or a cut name keeps at least 40 % of the room. Else it goes under the name (the smallest canvas, 1280 x 720
    /// units, with a slider): never into the picker.</summary>
    internal static bool BadgeBeside(float label, float badge, float room, float gap) => room - badge - gap >= Math.Min(label, room * 0.4f);

    // A field's Needs restart badge (a change saved for the next launch): its text, its width in pixels and whether it sits
    // beside the name (BadgeBeside) in a row from x0 to x1 with its tiles (null: another picker); null without one
    private static (string Text, float Width, bool Beside)? RestartBadge(UiDraw ui, SettingField f, SettingTileLayout? tiles, float x0, float x1, float s)
    {
        if (!f.RestartPending) return null;
        var text = KilnText.T("settingspage.marker.restart");
        var w = ui.MeasureStyledText(text, GameTextStyle.UiMark).Width + 36 * s;
        var room = x1 - x0 - ControlWidth(ui, f, tiles, x1 - x0, s) - 24 * s;
        return (text, w, BadgeBeside(ui.MeasureStyledText(f.Label, GameTextStyle.UiBody).Width, w, room, 12 * s));
    }

    // One field's row, `h` pixels tall over its error's line: its name (with its Needs restart badge beside it, and under it in
    // smaller type its note: why it is locked, when a change applies, the chosen tile's name; the badge first on that line when
    // the row is too narrow for it beside the name), its picker on the right (its tiles as Body laid them out, null for
    // another picker), a refusal under the row. x0: where its name begins; its arrow is before that (ArrowDraw). Answers whether
    // its picker has the focus and whether the pointer is on it.
    private (bool Focused, bool Hovered, bool FocusRequested) FieldRowDraw(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, SettingField f,
        SettingTileLayout? tiles, RowPlace place, float x0, float y, float x1, float h, bool defaultFocus)
    {
        var s = ctx.Scale;
        var shown = _editor.Shown(owner.Id, f);
        var note = RowNote(f, shown, tiles);
        var g = Grow(t);
        var cw = ControlWidth(ui, f, tiles, x1 - x0, s, shown);
        var labelH = ui.MeasureStyledText(f.Label, GameTextStyle.UiBody).Height;
        var badge = RestartBadge(ui, f, tiles, x0, x1, s);
        var below = badge is { Beside: false };
        var bh = 24 * s * g;
        // the name and its second line (the note, the badge when it is not beside the name) as one block centred on the row,
        // the second line 2 units under the name
        var noteH = note is null ? 0 : ui.MeasureStyledText(note, GameTextStyle.UiSecondary).Height;
        var secondH = Math.Max(noteH, below ? bh : 0);
        var ly = MathF.Round(y + (h - labelH - (secondH > 0 ? secondH + 2 * s * g : 0)) / 2);
        var secondY = ly + labelH + 2 * s * g;
        var room = x1 - x0 - cw - 24 * s;
        var label = SettingsDraw.Fit(ui, f.Label, GameTextStyle.UiBody, badge is { Beside: true } b ? room - b.Width - 12 * s : room);
        SettingsDraw.Text(ui, t, x0, ly, label, GameTextStyle.UiBody, f.Unused ? UiToken.Muted : null);
        ArrowDraw(ui, ctx, t, owner, f, place, x0, ly + labelH / 2, y, h);
        var noteX = x0;
        if (badge is { } badgeAt)
        {
            // the badge beside the name, on its line (plate 16 had it on a line of its own under the name); on a row too narrow
            // for that, first on the second line, the note after it
            float bx = x0, by = MathF.Round(secondY + (secondH - bh) / 2);
            if (badgeAt.Beside)
            {
                bx = x0 + ui.MeasureStyledText(label, GameTextStyle.UiBody).Width + 12 * s;
                by = MathF.Round(ly + (labelH - bh) / 2);
            }
            else noteX = x0 + badgeAt.Width + 12 * s;
            ui.PlaceNextWidget(bx, by, bx + badgeAt.Width, by + bh);
            ui.StateBadge(badgeAt.Text, UiTone.Warn, new UiWidgetOptions { Compact = true });
        }
        var noteRoom = room - (noteX - x0);
        if (note is not null && noteRoom > 12 * s)
            SettingsDraw.Text(ui, t, noteX, MathF.Round(secondY + (secondH - noteH) / 2),
                SettingsDraw.Fit(ui, note, GameTextStyle.UiSecondary, noteRoom), GameTextStyle.UiSecondary, UiToken.Sub);
        if (f.Error is { } err)
            SettingsDraw.Text(ui, t, x0, y + h - 4 * s, SettingsDraw.Fit(ui, err, GameTextStyle.UiSecondary, x1 - x0), GameTextStyle.UiSecondary, UiToken.Bad);

        var key = FieldKey(f.Key);
        var focusHere = false;
        var focusRequested = ctx.WantsFocus(key) || defaultFocus || _itemsLeft == f.Key;
        if (_itemsLeft == f.Key) _itemsLeft = null;  // its item page closed
        if (focusRequested)
        {
            if (tiles is null || !f.Editable) ui.FocusKeyboardHere();
            else focusHere = true;  // the chosen tile takes it
        }
        if (tiles is { } layout)
        {
            var (focusedTile, hoveredTile) = Tiles(ui, ctx, t, owner, f, shown, layout, x1, MathF.Round(y + (h - layout.Height * s) / 2), focusHere);
            if (focusedTile) ctx.Focused(key);
            return (focusedTile, hoveredTile, focusRequested);
        }
        var ch = ControlRow * s;
        float cx0 = x1 - cw, cy0 = MathF.Round(y + (h - ch) / 2), cx1 = x1, cy1 = cy0 + ch;
        var id = "##" + f.Key;
        if (!f.Editable)
        {
            // a locked value: read, never changed here; still focusable so the inspector can say why. The value and its
            // inspect mark, an outlined diamond (the mock's "6 ◇", settings.js readvalue), over one underline
            var text = SettingsText.Value(f, shown);
            float mark = LockMark * s, cy = y + h / 2;
            var maxW = Math.Max(0, (f.Kind == SettingControl.Items ? (x1 - x0) * 0.5f : cw) - mark - LockMarkGap * s);
            if (maxW > 0) text = SettingsDraw.Fit(ui, text, GameTextStyle.UiControl, maxW);
            var (tw, th) = ui.MeasureStyledText(text, GameTextStyle.UiControl);
            var tx = x1 - mark - LockMarkGap * s - tw;
            SettingsDraw.MoveTo(ui, tx - 6 * s, y + (h - th) / 2 - 6 * s);
            ui.Selectable(id, false, x1 - tx + 6 * s, th + 12 * s);  // ends at x1: a wider one, focused, moved the whole panel sideways
            var it = ui.LastItem;
            SettingsDraw.Text(ui, t, tx, y + (h - th) / 2, text, GameTextStyle.UiControl, UiToken.Sub);
            // inside it, what is behind: the form's book panel (its gradient, top to bottom of the work area), the row's highlight
            var c = ctx.Content;
            var ground = SettingsDraw.Mix(t[UiToken.ListTop], t[UiToken.ListBottom], c.Height > 0 ? Math.Clamp((cy - c.Y) / c.Height, 0, 1) : 0);
            SettingsDraw.DiamondOutline(ui, x1 - mark / 2, cy, mark, t[UiToken.Sub], ground, s, f.Key == _inspected ? t[UiToken.Selected] : null);
            ui.DrawRect(UiLayer.Window, tx, y + (h + th) / 2 + 2 * s, x1, y + (h + th) / 2 + 3 * s, t[UiToken.Muted]);
            if (it.Focused) ctx.Focused(key);
            return (it.Focused, it.Hovered, focusRequested);
        }
        ui.PlaceNextWidget(cx0, cy0, cx1, cy1);
        UiWidgetState st;
        switch (f.Kind)
        {
            case SettingControl.Toggle:
            {
                var v = shown is true;
                if (ui.Toggle(id, ref v, new UiWidgetOptions { Compact = true })) _editor.Change(_target, owner.Id, f, v, false, ctx.NowMs);
                st = ui.LastWidget;
                break;
            }
            case SettingControl.Slider:
            {
                var v = (float)(shown is double d ? d : 0);
                // - / + buttons at the track's ends, one step each, repeating while held (HTR, 0.2.0-dev.33.17)
                var changed = ui.ValueSlider(id, ref v, (float)f.Min, (float)f.Max, (float)f.Step, SettingsText.SliderFormat(f),
                    new UiWidgetOptions { NudgeButtons = true });
                st = ui.LastWidget;
                if (changed) _editor.Change(_target, owner.Id, f, Math.Round(v, Math.Clamp(f.Digits, 0, 6)), st.Active && !st.Submitted, ctx.NowMs);
                if (st.GestureEnd || st.Submitted || !st.Active && _editor.Holding(owner.Id, f.Key)) _editor.End(_target, owner.Id, f.Key, ctx.NowMs);
                if (st.Cancelled) _editor.Cancel(_target, owner.Id, f.Key);
                break;
            }
            case SettingControl.Choice:
            {
                var i = f.ChoiceIndex(shown);
                if (ui.Dropdown(id, ref i, SettingsDraw.Labels(f)) && i >= 0 && i < f.Choices.Count)
                    _editor.Change(_target, owner.Id, f, f.Choices[i].Value, false, ctx.NowMs);
                st = ui.LastWidget;
                if (ctx.Nav.IsOpen && st.Active && !st.Changed && !st.Cancelled)
                {
                    _popupField = f.Key;
                    _popupChoice = st.HighlightedChoice is { } hi && hi >= 0 && hi < f.Choices.Count ? f.Choices[hi].Value : null;
                }
                break;
            }
            case SettingControl.Items when f.Items is not null:
                ItemsButton(ui, t, f, shown, cx0, cy0, cx1, cy1, s);
                st = ui.LastWidget;
                break;
            default:
            {
                var text = shown as string ?? "";
                if (ui.TextBox(id, ref text, f.Hint ?? "", 512)) _editor.Change(_target, owner.Id, f, text, true, ctx.NowMs);
                st = ui.LastWidget;
                if (st.Cancelled) _editor.Cancel(_target, owner.Id, f.Key);
                else if (st.Submitted || st.GestureEnd || !st.Active && _editor.Holding(owner.Id, f.Key)) _editor.End(_target, owner.Id, f.Key, ctx.NowMs);
                break;
            }
        }
        // typing (a text, a slider's number: its "e" too) keeps the letter keys from the shell's Q / E; Back and the section keys
        // while a widget holds the press (a drag, an open list, an edit Esc / B cancels) the shell leaves alone by itself
        // (UiWidgets.HeldBack)
        if (st.Active && f.Kind is SettingControl.Text or SettingControl.Slider) ctx.HoldKeys();
        if (st.Focused) ctx.Focused(key);
        return (st.Focused, st.Hovered, focusRequested);
    }

    // A choice as a row of swatches or item slots (lane C6; plate 16, style.css .swatches / .slots), right-aligned at x1 from
    // top y, wrapping to a second line: each tile is the game's item slot (kiln.ui.widgets: its focus ring, hover, press and
    // sounds; the chosen one keeps its gold outline), a swatch's colour filling it inside a 5-unit rim. Left / Right move
    // between tiles, Enter / A chooses (one change, one Undo step, as the drop-down's), the pointer on a tile names its option.
    // A locked setting: the tiles disabled, one focus stop over them (the inspector says why). Answers focus and hover.
    private (bool Focused, bool Hovered) Tiles(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, SettingField f,
        object? shown, SettingTileLayout layout, float x1, float y, bool focusHere)
    {
        var s = ctx.Scale;
        var bx = x1 - layout.Width * s;
        var chosen = f.ChoiceIndex(shown);
        bool focused = false, hovered = false, anyClicked = false;
        int focusedTile = -1, hoveredTile = -1;
        if (!f.Editable)
        {
            // read, never changed here; still focusable so the inspector can say why
            SettingsDraw.MoveTo(ui, bx - 6 * s, y - 6 * s);
            ui.Selectable("##" + f.Key, false, layout.Width * s + 12 * s, layout.Height * s + 12 * s);
            var it = ui.LastItem;
            (focused, hovered) = (it.Focused, it.Hovered);
        }
        using var scope = ui.Id(f.Key);  // the tiles' ids under the field's: no new strings each frame
        for (var i = 0; i < f.Choices.Count; i++)
        {
            var c = f.Choices[i];
            var (ox, oy) = layout.At(i);
            float x0 = bx + ox * s, y0 = y + oy * s, tx1 = x0 + layout.Tile * s, ty1 = y0 + layout.Tile * s;
            if (focusHere && i == Math.Max(0, chosen)) ui.FocusKeyboardHere();
            ui.PlaceNextWidget(x0, y0, tx1, ty1);
            var options = new UiWidgetOptions { Selected = i == chosen, Disabled = !f.Editable };
            var clicked = ui.ItemSlotTile(TileId(i),
                f.Visual == SettingVisual.Items ? SettingItems.Picture(c.Item) : null, f.Visual == SettingVisual.Items ? c.Rarity : null, options);
            var st = ui.LastWidget;
            if (c.Swatch is { } colour)
            {
                var rim = 5 * s;
                ui.DrawRect(UiLayer.Window, x0 + rim, y0 + rim, tx1 - rim, ty1 - rim, f.Editable ? colour : colour.WithAlpha(110));
            }
            if (!f.Editable) continue;
            ui.Tooltip(c.Label);  // the option's name, never its id
            if (st.Focused) { focused = true; focusedTile = i; }
            if (st.Hovered) { hovered = true; hoveredTile = i; }
            if (clicked)
            {
                anyClicked = true;
                if (i != chosen) _editor.Change(_target, owner.Id, f, c.Value, false, ctx.NowMs);
            }
        }
        if (ctx.Nav.IsOpen && f.Editable)
        {
            if (anyClicked) _frameTileClicked = f.Key;
            if (focusedTile >= 0) _frameTileFocus = (f.Key, focusedTile);
            if (hoveredTile >= 0) _frameTileHover = (f.Key, hoveredTile);
        }
        return (focused, hovered);
    }

    private static string[] _tileIds = [];

    // "##t0", "##t1", ...: made once per index (render thread)
    private static string TileId(int i)
    {
        if (i >= _tileIds.Length)
        {
            var more = new string[Math.Max(i + 1, _tileIds.Length * 2)];
            _tileIds.CopyTo(more, 0);
            for (var k = _tileIds.Length; k < more.Length; k++) more[k] = "##t" + k.ToString(CultureInfo.InvariantCulture);
            _tileIds = more;
        }
        return _tileIds[i];
    }

    // the room a slider's - / + buttons take (kiln.ui.widgets' KILN_UI_W_NUDGE: two 22-unit buttons, 6 units from the track)
    internal const float SliderNudgeUnits = 56;

    /// <summary>A picker's width in pixels in a row <paramref name="rowPx"/> pixels wide (style.css .toggle, .ranger, .select, a
    /// text field): its <paramref name="tiles"/>' block (the row's layout, <see cref="SettingTiles.Of"/>; null for another
    /// picker), else a drop-down as wide as its longest choice needs (at least the plate's 170 units), at most 45 % of the row.</summary>
    internal static float ControlWidth(UiDraw ui, SettingField f, SettingTileLayout? tiles, float rowPx, float s, object? shown = null)
    {
        if (tiles is { } layout) return layout.Width * s;
        switch (f.Kind)
        {
            case SettingControl.Toggle:
            {
                // kiln.ui.widgets' compact toggle: its 46-unit switch, a 6-unit gap and its On / Off word (wider with the text
                // scale), at least the widget's 80 units
                var word = Math.Max(ui.MeasureStyledText(KilnText.T("widgets.on"), GameTextStyle.UiControl).Width,
                    ui.MeasureStyledText(KilnText.T("widgets.off"), GameTextStyle.UiControl).Width);
                return Math.Max(80 * s, 52 * s + word + 2 * s);
            }
            // the slider and its - / + buttons' 56 units; in a narrow row (the smallest canvas) the buttons take their room
            // from the track instead, so the name keeps the room it had: at most half the row, never under the slider alone
            case SettingControl.Slider: return Math.Max(218 * s, Math.Min((218 + SliderNudgeUnits) * s, rowPx * 0.5f));
            case SettingControl.Items:
            {
                if (!f.Editable)
                {
                    var textW = ui.MeasureStyledText(SettingsText.Value(f, shown ?? f.Value), GameTextStyle.UiControl).Width;
                    return Math.Min(rowPx * 0.5f, textW + (LockMark + LockMarkGap) * s);
                }
                // the icons take what the setting's name (and the gap after it) leaves, the button at most half the row
                var name = ui.MeasureStyledText(f.Label, GameTextStyle.UiBody).Width + 24 * s;
                var button = ItemsButtonWidth(ui, f, shown ?? f.Value, rowPx * 0.5f, s);
                return button + ItemsIcons(f, shown ?? f.Value, rowPx - name - button, s) * (ItemIconSize + ItemIconGap) * s;
            }
            case SettingControl.Choice:
            {
                var widest = 0f;
                foreach (var c in f.Choices) widest = Math.Max(widest, ui.MeasureStyledText(c.Label, GameTextStyle.UiControl).Width);
                return Math.Clamp(widest + 64 * s, 170 * s, Math.Max(170 * s, rowPx * 0.45f));
            }
            default: return Math.Min(320 * s, rowPx * 0.5f);
        }
    }

    /// <summary>How much a row's height and its lines' places grow: the player's text scale above 1 (Settings > Kiln, Text
    /// size), so larger text never runs into the line under it; 1 at 100 % and below (the plates' places).</summary>
    internal static float Grow(UiTokens t) => Math.Max(1f, t.TextScale > 0 ? t.TextScale : 1f);

    // A mod's action rows (plate 17): its caption 53 units under the rows, what the buttons do, the buttons (its main action in
    // gold), its status. Answers where it ends.
    private float Actions(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, string modId, float x0, float x1, float y,
        string term)
    {
        var s = ctx.Scale;
        var rows = SettingsActions.Of(modId);
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            // asked only while a term is set: no list of labels is made for a form that is not searched
            if (term.Length > 0 && !SettingsDirectory.ActionsMatch(row.Actions.Caption, row.Buttons.Select(a => a.Label), term)) continue;
            using var _ = ui.Id("kiln.settings.actions." + r);
            var cy = y + 53 * s;
            SettingsDraw.Divider(ui, x0, cy, row.Actions.Caption ?? KilnText.T("settingspage.actions", ("mod", owner.Name)), s);
            y = cy + 21 * s;
            if (row.Actions.Description is { Length: > 0 } about)
                y = SettingsDraw.Paragraph(ui, t, about, GameTextStyle.UiBody, UiToken.Sub, x0, y, x1 - x0, s);
            SettingsDraw.MoveTo(ui, x0, y + 24 * s);
            var bottom = y + 24 * s;
            for (var i = 0; i < row.Buttons.Count; i++)
            {
                var a = row.Buttons[i];
                if (i > 0) ui.SameLine(0, 14 * s);
                var key = $"action:{r}:{i}";
                if (ctx.WantsFocus(key)) ui.FocusKeyboardHere();
                if (ui.ActionButton(a.Label + "##" + i, a.Kind, new UiWidgetOptions { Disabled = !SettingsActions.Enabled(row, a), Compact = true }))
                    SettingsActions.Run(row, a);
                var st = ui.LastWidget;
                if (st.Focused) ctx.Focused(key);
                bottom = Math.Max(bottom, st.MaxY);
            }
            y = bottom;
            if (SettingsActions.Status(row) is { Length: > 0 } status)
                y = SettingsDraw.Paragraph(ui, t, status, GameTextStyle.UiSecondary, UiToken.Sub, x0, y + 18 * s, x1 - x0, s);
            // a callback of the row threw (logged once to the mod's log): said here, in words
            if (SettingsActions.ErrorOf(row) is { } failed)
                y = SettingsDraw.Paragraph(ui, t, failed, GameTextStyle.UiSecondary, UiToken.Bad, x0, y + 12 * s, x1 - x0, s);
        }
        return y;
    }

    /// <summary>Kiln's own row in its settings that opens the HUD page: enabled while the HUD section is on the rail (in a world),
    /// else disabled with the reason. The page's own pure rule (tests).</summary>
    internal static (bool Enabled, string? Why) HudButton(bool listed) => listed ? (true, null) : (false, KilnText.T("hudpage.note.noworld"));

    /// <summary>The click: the shell shows the HUD page, never an unlisted one. False when it did nothing.</summary>
    internal static bool OpenHud(ShellPageContext ctx)
    {
        if (!ctx.Nav.IsListed(ShellSection.Hud)) return false;
        ctx.Go(ShellSection.Hud);
        return true;
    }

    // Kiln's own action row under its settings (as a mod's, plate 17): HUD, what it does, the button, the reason when it is off.
    private float HudRow(UiDraw ui, ShellPageContext ctx, UiTokens t, float x0, float x1, float y)
    {
        var s = ctx.Scale;
        using var _ = ui.Id("kiln.settings.hud");
        var cy = y + 53 * s;
        SettingsDraw.Divider(ui, x0, cy, KilnText.T("settingspage.hud.caption"), s);
        y = SettingsDraw.Paragraph(ui, t, KilnText.T("settingspage.hud.about"), GameTextStyle.UiBody, UiToken.Sub, x0, cy + 21 * s, x1 - x0, s);
        SettingsDraw.MoveTo(ui, x0, y + 24 * s);
        var (enabled, why) = HudButton(ctx.Nav.IsListed(ShellSection.Hud));
        if (ctx.WantsFocus("action:hud")) ui.FocusKeyboardHere();
        if (ui.ActionButton(KilnText.T("settingspage.hud.button") + "##hud", UiButtonKind.Secondary, new UiWidgetOptions { Disabled = !enabled, Compact = true }))
            OpenHud(ctx);
        var st = ui.LastWidget;
        if (st.Focused) ctx.Focused("action:hud");
        y = Math.Max(y + 24 * s, st.MaxY);
        if (why is not null) y = SettingsDraw.Paragraph(ui, t, why, GameTextStyle.UiSecondary, UiToken.Sub, x0, y + 18 * s, x1 - x0, s);
        return y;
    }

    /// <summary>The form's bar for a frame (<see cref="BarLayout"/>): the mod whose remembered placement it offers to clear
    /// (null: no Clear UI placement button), its buttons' labels, widths in pixels and slots (Undo, Reset to defaults and
    /// Clear UI placement; while the placement question waits in the bar, its keep and clear), where that question's words
    /// go, and how many rows it takes.</summary>
    internal sealed record BarPlan(string? ClearMod, string[] Labels, float[] Widths, (float X, int Row)[] Slots, int Rows,
        (float X, int Row, string Text)? Ask = null);

    /// <summary>A compact bar button's width in pixels for its label (kiln.ui.widgets' button_width: the label and
    /// <see cref="BarButtonPad"/> units each side, at least <see cref="BarButtonMin"/> units).</summary>
    internal static float BarButtonWidth(float labelW, float s) => MathF.Max(BarButtonMin * s, labelW + 2 * BarButtonPad * s);

    /// <summary>Buttons <paramref name="widths"/> pixels wide laid out from <paramref name="left"/> to <paramref name="right"/>:
    /// left to right <see cref="BarGap"/> units apart, a button that would run past <paramref name="right"/> starting a row of
    /// its own under them (the first of a row always stays: a button wider than the bar is never moved off it). Keyboard,
    /// controller and mouse reach them in the same order wherever they land. Answers each one's left edge and row, and how
    /// many rows there are.</summary>
    internal static ((float X, int Row)[] Slots, int Rows) BarRows(ReadOnlySpan<float> widths, float left, float right, float s)
    {
        var slots = new (float X, int Row)[widths.Length];
        var row = 0;
        var end = left;
        for (var i = 0; i < widths.Length; i++)
        {
            var x = i == 0 ? left : end + BarGap * s;
            if (i > 0 && x + widths[i] > right + 0.5f)
            {
                row++;
                x = left;
            }
            slots[i] = (x, row);
            end = x + widths[i];
        }
        return (slots, row + 1);
    }

    /// <summary>Where the bar's "(saved when a world runs)" note starts: 18 units after its last button, on that button's row,
    /// and the room left there up to <paramref name="right"/> (the note is cut to it, SettingsDraw.Fit).</summary>
    internal static (float X, int Row, float Room) BarNote(BarPlan bar, float right, float s)
    {
        var (x, row) = bar.Slots[^1];
        x += bar.Widths[^1] + 18 * s;
        return (x, row, right - x);
    }

    /// <summary>The form's bar this frame, laid out before the fields (they end over it): Undo, Reset to defaults and, for a
    /// mod Kiln remembers a window or screen of, Clear UI placement, wrapped onto a second row where the form is too narrow
    /// for the three (1280 x 720 at a 150 % Kiln size, or longer words in another language). While the placement question
    /// waits in the bar its keep and clear take the buttons' place and its words go beside them when they fit there whole,
    /// else on a row of their own under them (never cut to a few letters); the bar is never shorter than the buttons'.</summary>
    private BarPlan BarLayout(UiDraw ui, UiTokens t, SettingsOwner owner, float px, float pr, float s)
    {
        float left = px + 30 * s, right = pr - 30 * s;
        var clear = owner.Kind == SettingsOwnerKind.Mod && owner.ModId is { } mod && UiPlacements.HasEntries(mod) ? mod : null;
        string[] labels = clear is null
            ? [KilnText.T("settingspage.undo"), KilnText.T("settingspage.reset.button")]
            : [KilnText.T("settingspage.undo"), KilnText.T("settingspage.reset.button"), KilnText.T("settingspage.placement.button")];
        var widths = Widths(labels);
        var (slots, rows) = BarRows(widths, left, right, s);
        if (_confirmPlacement is not { } cp) return new BarPlan(clear, labels, widths, slots, rows);
        string[] asking = [KilnText.T("settingspage.placement.keep"), KilnText.T("settingspage.placement.confirm")];
        var askWidths = Widths(asking);
        var (askSlots, askRows) = BarRows(askWidths, left, right, s);
        var ask = KilnText.T("settingspage.placement.ask", ("owner", cp.Owner));
        var last = askSlots[^1];
        var beside = last.X + askWidths[^1] + 18 * s;
        (float X, int Row, string Text) words = beside + SettingsDraw.Measure(ui, t, ask, GameTextStyle.UiSecondary).W <= right
            ? (beside, last.Row, ask)
            : (left, askRows++, ask);
        return new BarPlan(clear, asking, askWidths, askSlots, Math.Max(rows, askRows), words);

        float[] Widths(string[] of)
        {
            var w = new float[of.Length];
            for (var i = 0; i < of.Length; i++) w[i] = BarButtonWidth(SettingsDraw.Measure(ui, t, of[i], GameTextStyle.UiButton).W, s);
            return w;
        }
    }

    // The bar under the form: Undo, Reset to defaults and (a mod's form, with something remembered for it) Clear UI
    // placement, in the rows BarLayout gave them, or the question one of them waits on (keep is focused first).
    private void Bar(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, float px, float pr, float barY, BarPlan bar)
    {
        var s = ctx.Scale;
        ui.DrawRect(UiLayer.Window, px + 30 * s, barY, pr - 30 * s, barY + 1 * s, t[UiToken.Rule]);
        SettingsDraw.MoveTo(ui, px + 30 * s, barY + 23 * s);
        var plan = _formPlan;  // read with the owner (FormOwner)
        if (_confirmReset is { } yes)
        {
            if (plan.Count == 0)
            {
                _confirmReset = null;
                return;
            }
            if (ui.ActionButton(KilnText.T("settingspage.reset.keep"), UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, DefaultFocus = true }))
                _confirmReset = null;
            ui.SameLine(0, 10 * s);
            if (ui.ActionButton(KilnText.T("settingspage.reset.confirm"), UiButtonKind.DestructivePlain, new UiWidgetOptions { Compact = true }))
            {
                _confirmReset = null;
                yes();
            }
            ui.SameLine(0, 18 * s);
            var q = ui.Cursor;
            var ask = KilnText.Plural("settingspage.reset.ask", plan.Count);
            var also = SettingsDirectory.HiddenBy(plan, _formTerm);
            var askY = also > 0 ? barY + 44 * s - SettingsDraw.LineHeight(ui, t, GameTextStyle.UiSecondary, s) : barY + 34 * s;
            SettingsDraw.Text(ui, t, q.ScreenX, askY, SettingsDraw.Fit(ui, ask, GameTextStyle.UiSecondary, pr - 30 * s - q.ScreenX),
                GameTextStyle.UiSecondary, UiToken.Sub);
            if (also > 0)  // on a line of its own: cut with the first it would not be read
                SettingsDraw.Text(ui, t, q.ScreenX, barY + 45 * s, SettingsDraw.Fit(ui, KilnText.Plural("shell.confirm.reset.hidden", also),
                    GameTextStyle.UiSecondary, pr - 30 * s - q.ScreenX), GameTextStyle.UiSecondary, UiToken.Warn);
            return;
        }
        if (_confirmPlacement is { } cp && bar.Ask is { } words)
        {
            At(0);
            if (ui.ActionButton(bar.Labels[0], UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, DefaultFocus = true }))
                _confirmPlacement = null;
            At(1);
            if (ui.ActionButton(bar.Labels[1], UiButtonKind.DestructivePlain, new UiWidgetOptions { Compact = true }))
            {
                _confirmPlacement = null;
                cp.OnYes();
            }
            // beside the buttons when the words fit there whole, else on their own row (cut only where even the bar is short)
            var room = pr - 30 * s - words.X;
            if (room > 24 * s)
                SettingsDraw.Text(ui, t, words.X, barY + (BarButtonTop + 11 + words.Row * BarRow) * s,
                    SettingsDraw.Fit(ui, words.Text, GameTextStyle.UiSecondary, room), GameTextStyle.UiSecondary, UiToken.Sub);
            return;
        }
        At(0);
        if (ui.ActionButton(bar.Labels[0], UiButtonKind.Secondary,
                new UiWidgetOptions { Compact = true, Disabled = !_editor.History.CanUndo(owner.Id) && !_editor.HoldingAny }))
        {
            _editor.Undo(_target, owner.Id, ctx.NowMs);
            _owners = null;
        }
        At(1);
        if (ui.ActionButton(bar.Labels[1], UiButtonKind.Secondary,
                new UiWidgetOptions { Compact = true, Disabled = plan.Count == 0 }))
        {
            var id = owner.Id;
            AskReset(owner.Name, () =>
            {
                // the owner as it is when the player says yes (its fields may have changed while the question was up)
                if (SettingsOwners.Source(id) is { } src) _editor.Reset(_target, id, src.Owner().Fields, ctx.NowMs);
                _owners = null;
            }, SettingsDirectory.HiddenBy(plan, _formTerm));
        }
        // Clear UI placement: a mod's form only, only while Kiln remembers a window or screen of it (nothing to clear, no
        // button — not a permanently disabled one; BarLayout). Never a delete straight from the click: it asks first
        // (AskClearPlacement). On a narrow form it is on the bar's second row, under Undo.
        if (bar.ClearMod is { } mod)
        {
            At(2);
            if (ui.ActionButton(bar.Labels[2], UiButtonKind.Secondary, new UiWidgetOptions { Compact = true }))
                AskClearPlacement(owner.Name, () =>
                {
                    // RemoveMod schedules the file's write on the debounce worker; this callback runs on the render thread,
                    // where UiPlacements.Flush is not allowed (it blocks on the write). The write lands a moment later.
                    UiPlacements.RemoveMod(mod);
                    // the mod's remembering windows and screens go back to their defaults on the next frame they draw (the
                    // closed ones at their next open) and are not remembered again until the player moves one, so neither
                    // the redraw behind the settings menu nor imgui.ini undoes the clear (UiPlacer.ClearRemembered)
                    UiEngine.ClearPlacementOfMod(mod);
                    _owners = null;
                });
        }
        if (ConfigScreens.Waiting)
        {
            // after the last button, cut to what is left of its row (German and Spanish say it longer than the room beside
            // Undo and Reset to defaults on a narrow form): never past the panel's edge
            var (x, row, room) = BarNote(bar, pr - 30 * s, s);
            if (room > 24 * s)
                SettingsDraw.Text(ui, t, x, barY + (BarButtonTop + 11 + row * BarRow) * s,
                    SettingsDraw.Fit(ui, KilnText.T("config.saved_later"), GameTextStyle.UiSecondary, room), GameTextStyle.UiSecondary, UiToken.Muted);
        }

        // a button's place: its slot's left edge, its row under the bar's rule
        void At(int i) => SettingsDraw.MoveTo(ui, bar.Slots[i].X, barY + (BarButtonTop + bar.Slots[i].Row * BarRow) * s);
    }

    /// <summary>Reset to defaults asks first (DESIGN.md: focus starts on keeping the settings): Kiln's confirmation in the shell
    /// (ConfirmPanel, plate 11); without one to ask in (ConfirmPanel.Ask null: no Kiln surface, or Kiln's own questions full) the
    /// question in the form's bar, as before. <paramref name="hidden"/>: how many of the settings it changes the form's search
    /// hides (<see cref="SettingsDirectory.HiddenBy"/>).</summary>
    internal void AskReset(string ownerName, Action onYes, int hidden = 0)
    {
        if (ConfirmPanel.Ask(ConfirmQuestion.ResetSettings(ownerName, hidden), yes => { if (yes) onYes(); }) is not null) return;
        _confirmReset = onYes;
    }

    /// <summary>Clear UI placement asks first too (no delete path without asking — the reset's pattern; DESIGN.md: focus
    /// starts on keeping): Kiln's confirmation in the shell (ConfirmPanel, plate 11); without one to ask in (ConfirmPanel.Ask
    /// null: no Kiln surface, or Kiln's own questions full) the question in the form's bar, as the reset's.</summary>
    internal void AskClearPlacement(string ownerName, Action onYes)
    {
        if (ConfirmPanel.Ask(ConfirmQuestion.ClearPlacement(ownerName), yes => { if (yes) onYes(); }) is not null) return;
        _confirmPlacement = (ownerName, onYes);
    }

    /// <summary>Tests: the form's bar asks the reset question (the fallback of <see cref="AskReset"/>).</summary>
    internal bool AsksResetInBar => _confirmReset is not null;

    /// <summary>Tests: the form's bar asks the clear-placement question (the fallback of <see cref="AskClearPlacement"/>).</summary>
    internal bool AsksPlacementInBar => _confirmPlacement is not null;
}

/// <summary>Drawing helpers of the Settings page: text in a token's colour, measuring, fitting and wrapping.</summary>
internal static class SettingsDraw
{
    private static readonly Dictionary<(GameTextStyle, UiToken, uint), UiTokenOverride> Inks = [];
    private static readonly Dictionary<string, (string[] Labels, IReadOnlyList<SettingChoice> Of)> ChoiceLabels = new(StringComparer.Ordinal);

    /// <summary>Text in a type style, in <paramref name="ink"/> (null: the style's own colour).</summary>
    public static void Text(UiDraw ui, UiTokens t, float x, float y, string text, GameTextStyle style, UiToken? ink = null,
        TextAlign align = TextAlign.Left)
    {
        if (string.IsNullOrEmpty(text)) return;
        var type = t.TypeOf(style);
        if (ink is null || ink == type.Color)
        {
            ui.StyledText(x, y, text, style, 0, align);
            return;
        }
        if (!Inks.TryGetValue((style, ink.Value, t.Revision), out var o))
        {
            if (Inks.Count > 64) Inks.Clear();
            Inks[(style, ink.Value, t.Revision)] = o = new UiTokenOverride().SetType(style, type with { Color = ink.Value });
        }
        using (ui.TokenOverride(o)) ui.StyledText(x, y, text, style, 0, align);
    }

    public static (float W, float H) Measure(UiDraw ui, UiTokens t, string text, GameTextStyle style) => ui.MeasureStyledText(text, style);

    private static readonly UiNineSliceOptions Stretched = new() { Stretch = true };

    /// <summary>The colour <paramref name="k"/> of the way from <paramref name="a"/> to <paramref name="b"/> (0 to 1).</summary>
    public static Color Mix(Color a, Color b, float k)
    {
        byte L(byte x, byte y) => (byte)Math.Clamp(MathF.Round(x + (y - x) * k), 0, 255);
        return new Color(L(a.R, b.R), L(a.G, b.G), L(a.B, b.B), L(a.A, b.A));
    }

    /// <summary>An outlined diamond <paramref name="size"/> pixels tall centred on (cx, cy): the game's diamond in
    /// <paramref name="edge"/>, a smaller one inside in what is behind it (<paramref name="ground"/>, then <paramref name="over"/>
    /// as a row's highlight lies over it); a square where the art is not loaded (as the Keys page's shared-binding mark).</summary>
    public static void DiamondOutline(UiDraw ui, float cx, float cy, float size, Color edge, Color ground, float s, Color? over = null)
    {
        Diamond(ui, cx, cy, size, edge);
        Diamond(ui, cx, cy, size - 3 * s, ground);
        if (over is { } o) Diamond(ui, cx, cy, size - 3 * s, o);
    }

    private static void Diamond(UiDraw ui, float cx, float cy, float size, Color fill)
    {
        var art = UiGameLook.Art(UiArt.Diamond);
        var h = size / 2;
        if (art is { State: UiArtState.Ready } && ui.NineSlice(art, cx - h, cy - h, cx + h, cy + h, fill, UiLayer.Window, Stretched)) return;
        var q = h * 0.72f;
        ui.DrawRect(UiLayer.Window, cx - q, cy - q, cx + q, cy + q, fill);
    }

    /// <summary>A panel's whole inside as one region laid out by hand (its scroll range cannot then spill into the panel's own
    /// scroll bar): at the cursor, the space left. <paramref name="scroll"/>: it scrolls when what it holds is taller. Call
    /// EndChild whatever it answers.</summary>
    public static bool BeginInside(UiDraw ui, string id, bool scroll)
    {
        var c = ui.Cursor;
        var flags = UiWindowFlags.NoBackground | (scroll ? UiWindowFlags.None : UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse);
        return ui.BeginChild(id, Math.Max(1, c.AvailWidth), Math.Max(1, c.AvailHeight), UiChildFlags.NavFlattened, flags);
    }

    /// <summary>An item's icon in a small sunken box at a point in screen pixels, <paramref name="size"/> units wide and high:
    /// passive (no focus stop); null: the empty box (a text no item has).</summary>
    public static void ItemTile(UiDraw ui, UiTokens t, float x, float y, float size, ItemId? item, Color edge, float s, float line = 1)
    {
        float x1 = x + size * s, y1 = y + size * s;
        ui.DrawRect(UiLayer.Window, x, y, x1, y1, t[UiToken.Field]);
        if (item is { } id && SettingItems.Picture(id) is { } picture)
        {
            MoveTo(ui, x + 2 * s, y + 2 * s);
            ui.Image(picture, (size - 4) * s, (size - 4) * s);
        }
        ui.DrawRect(UiLayer.Window, x, y, x1, y1, edge, 0, Math.Max(1, MathF.Round(line * s)));
    }

    /// <summary>Puts the cursor at a point in screen pixels (Dear ImGui's cursor is window-local and moves with the window's
    /// scroll).</summary>
    public static void MoveTo(UiDraw ui, float x, float y)
    {
        var c = ui.Cursor;
        ui.SetCursor(x - c.WindowX, y - c.WindowY + c.ScrollY);
    }

    /// <summary><paramref name="text"/> cut with "…" to fit <paramref name="width"/> pixels.</summary>
    public static string Fit(UiDraw ui, string text, GameTextStyle style, float width)
    {
        if (width <= 0 || ui.MeasureStyledText(text, style).Width <= width) return text;
        return Cut(ui, text, style, width);  // (apart: the measuring closure is made only for a text that is cut)
    }

    private static string Cut(UiDraw ui, string text, GameTextStyle style, float width) =>
        TextFit.Ellipsize(text, width, t => ui.MeasureStyledText(t, style).Width);

    private static readonly Dictionary<(string Text, GameTextStyle Style, int Width, int Whole), IReadOnlyList<string>> Wraps = [];

    /// <summary><paramref name="text"/> in lines no wider than <paramref name="width"/> pixels, made once per text, style, width
    /// and the text's whole measured width (another font, size or text scale: made again; the game's faces arrive a few frames
    /// after the first one).</summary>
    public static IReadOnlyList<string> Lines(UiDraw ui, string text, GameTextStyle style, float width)
    {
        var key = (text, style, (int)width, (int)MathF.Round(ui.MeasureStyledText(text, style).Width * 4));
        if (Wraps.TryGetValue(key, out var hit)) return hit;
        if (Wraps.Count >= 256) Wraps.Clear();  // bounded: typed values and other widths leave the old ones here
        return Wraps[key] = Broken(ui, text, style, width);
    }

    private static IReadOnlyList<string> Broken(UiDraw ui, string text, GameTextStyle style, float width) =>
        SettingsText.Wrap(text, width, l => ui.MeasureStyledText(l, style).Width);

    /// <summary>A wrapped paragraph from (<paramref name="x"/>, <paramref name="y"/>), <paramref name="width"/> pixels wide, one
    /// line under the other at the style's line advance; answers where it ends.</summary>
    public static float Paragraph(UiDraw ui, UiTokens t, string text, GameTextStyle style, UiToken? ink, float x, float y, float width, float s,
        float lineHeight = 0)
    {
        var lines = Lines(ui, text, style, width);
        var lh = lineHeight > 0 ? lineHeight : LineHeight(ui, t, style, s);
        foreach (var line in lines)
        {
            Text(ui, t, x, y, Fit(ui, line, style, width), style, ink);
            y += lh;
        }
        return y;
    }

    /// <summary>A type style's line advance in pixels: its size times its line height (the design's type scale), at
    /// <paramref name="s"/> pixels per unit and the player's text scale.</summary>
    public static float LineHeight(UiDraw ui, UiTokens t, GameTextStyle style, float s)
    {
        var type = t.TypeOf(style);
        if (type.Size > 0 && type.LineHeight > 0) return type.Size * type.LineHeight * s * (t.TextScale > 0 ? t.TextScale : 1);
        return Math.Max(1, ui.MeasureStyledText("Ag", style).Height);
    }

    // kiln.ui.widgets' divider (widgets_state.h): 16 units over its caption's line, which is 1.2 times the caption's size
    private const float DividerTop = 16, CaptionLine = 16 * 1.2f;

    /// <summary>A group caption with the diamond-tipped rule from <paramref name="x"/> to the region's right edge, its middle at
    /// <paramref name="centreY"/> (kiln.ui.widgets' divider lays out at the cursor: it is put there).
    /// <paramref name="mark"/>: words in muted type at the rule's right end.</summary>
    public static void Divider(UiDraw ui, float x, float centreY, string caption, float s, string? mark = null)
    {
        MoveTo(ui, x, centreY - (DividerTop + CaptionLine / 2) * s);
        ui.SectionDivider(caption, mark);
    }

    /// <summary>A small filled arrow round a point: down for something open, right for something closed.</summary>
    public static void Arrow(UiDraw ui, float cx, float cy, float size, bool open, Color ink)
    {
        var half = MathF.Max(2, MathF.Round(size / 2));
        cx = MathF.Round(cx);
        cy = MathF.Round(cy);
        var from = MathF.Round(half / 2);
        for (var i = 0; i < half; i++)
        {
            float along = i - from, side = half - i;
            if (open) ui.DrawRect(UiLayer.Window, cx - side, cy + along, cx + side, cy + along + 1, ink);
            else ui.DrawRect(UiLayer.Window, cx + along, cy - side, cx + along + 1, cy + side, ink);
        }
    }

    /// <summary>A choice field's words for the drop-down (kept while the choices stay the same).</summary>
    public static IReadOnlyList<string> Labels(SettingField f)
    {
        if (ChoiceLabels.TryGetValue(f.Key, out var c) && c.Of.SequenceEqual(f.Choices)) return c.Labels;
        if (ChoiceLabels.Count > 256) ChoiceLabels.Clear();
        var labels = f.Choices.Select(x => x.Label).ToArray();
        ChoiceLabels[f.Key] = (labels, f.Choices);
        return labels;
    }
}

/// <summary>The directory's icons: Kiln's mark, the game's cogwheel for Graphics, each mod's icon (the modicons lane's
/// ModIcons: its own picture or its engine's default emblem), and Kiln's own glyph where a picture is not there (this game
/// build lacks the art, it does not load: never a blank slot, as the shell draws its icons).</summary>
internal static class SettingsIcons
{
    /// <summary>The game's cogwheel (the reference pack's INDEX.md: textures/07-icons/cogwheel.png), Graphics' icon and the
    /// inspector's motif.</summary>
    internal const string CogPath = "icons.genericIcons.settings";

    private static UiImage? _mark, _cog;
    private static bool _markTried, _cogSaid;
    private static readonly Dictionary<string, (UiImage? Image, long At)> ModImages = new(StringComparer.Ordinal);

    public static UiImage? Of(SettingsOwner o) => o.Kind switch
    {
        SettingsOwnerKind.Kiln => Mark(),
        SettingsOwnerKind.Graphics => Cog(),
        _ => o.ModId is { } m ? Mod(m) : null,
    };

    private static UiImage? Mark()
    {
        if (_markTried) return _mark;
        _markTried = true;
        try
        {
            using var st = typeof(SettingsIcons).Assembly.GetManifestResourceStream("Kiln.shell.kiln-mark.png");
            if (st is null) return null;
            using var ms = new MemoryStream();
            st.CopyTo(ms);
            _mark = Ui.LoadImage(ms.ToArray());
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Debug, "settings: Kiln's mark: " + e.Message);
        }
        return _mark;
    }

    // the game's own cogwheel, read at run time; Kiln.Ui never frees game art
    private static UiImage? Cog()
    {
        if (_cog is not null) return _cog;
        var art = UiGameLook.ArtAt(CogPath);
        if (art is not { State: UiArtState.Ready } || art.Handle == 0)
        {
            if (art is not { State: UiArtState.Loading } && !_cogSaid)
            {
                _cogSaid = true;
                UiEngine.Log(LogLevel.Info, $"the game's icon {CogPath} is {(art is null ? "not available" : art.State == UiArtState.Missing ? "not in this game build" : "not readable")}: Settings draws Kiln's own glyph there");
            }
            return null;
        }
        return _cog = new UiImage { Handle = art.Handle, Width = art.Width, Height = art.Height };
    }

    /// <summary>Kiln's glyph in an icon slot whose picture is not there (<paramref name="o"/>'s kind: a cog for Graphics, the
    /// ember diamond for Kiln and a mod), in <paramref name="tint"/>, inside x0..x1 / y0..y1.</summary>
    public static void Fallback(UiDraw ui, SettingsOwner o, float x0, float y0, float x1, float y1, Color tint)
    {
        float size = Math.Min(x1 - x0, y1 - y0), u = size / 26f, cx = (x0 + x1) / 2, cy = (y0 + y1) / 2, t = Math.Max(1, 2 * u);
        if (o.Kind == SettingsOwnerKind.Graphics)
        {
            Cogwheel(ui, cx, cy, size, tint);
            return;
        }
        // the ember diamond over a base (the shell's world glyph): the game's diamond mask, else a small square
        float h = 7 * u;
        if (UiGameLook.Art(UiArt.Diamond) is { State: UiArtState.Ready } art)
            ui.NineSlice(art, cx - h, cy - 2 * u - h, cx + h, cy - 2 * u + h, tint, UiLayer.Window, Stretched);
        else ui.DrawRect(UiLayer.Window, cx - h * 0.72f, cy - 2 * u - h * 0.72f, cx + h * 0.72f, cy - 2 * u + h * 0.72f, tint);
        ui.DrawRect(UiLayer.Window, cx - 8 * u, cy + 8 * u, cx + 8 * u, cy + 8 * u + t, tint);
    }

    private static readonly UiNineSliceOptions Stretched = new() { Stretch = true };

    /// <summary>Kiln's cogwheel (a ring and its hub, as the shell's Settings glyph), <paramref name="size"/> across.</summary>
    public static void Cogwheel(UiDraw ui, float cx, float cy, float size, Color tint)
    {
        float u = size / 26f, t = Math.Max(1, 2 * u);
        ui.DrawRect(UiLayer.Window, cx - 8 * u, cy - 8 * u, cx + 8 * u, cy + 8 * u, tint, 8 * u, t);
        ui.DrawRect(UiLayer.Window, cx - 3 * u, cy - 3 * u, cx + 3 * u, cy + 3 * u, tint, 3 * u);
    }

    private static UiImage? Mod(string modId)
    {
        var now = Environment.TickCount64;
        if (ModImages.TryGetValue(modId, out var c) && now - c.At < 2000) return c.Image;
        UiImage? image = null;
        try
        {
            // the mod's folder from Kiln's mod list, else from the Mods page's catalog (a mod of another engine, the preview),
            // so its own icon or its engine's emblem shows
            var (engine, folder) = FolderOf(modId);
            image = ModIcons.Image(ModIcons.For(engine, folder));
        }
        catch (Exception e) { UiEngine.Log(LogLevel.Debug, $"settings: {modId}'s icon: {e.Message}"); }
        if (ModImages.Count > 512) ModImages.Clear();
        ModImages[modId] = (image, now);
        return image;
    }

    private static (string Engine, string? Folder) FolderOf(string modId)
    {
        try
        {
            if (Mods.Get(modId)?.Directory is { Length: > 0 } dir) return ("kiln", dir);
        }
        catch (Exception) { }
        var row = ModCatalog.Snapshot(TimeSpan.FromSeconds(30)).AllParts().FirstOrDefault(m => m.Id == modId);
        return (row?.Engine ?? "kiln", row?.Folder);
    }
}
