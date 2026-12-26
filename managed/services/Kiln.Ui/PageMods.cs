// SPDX-License-Identifier: MIT
// The Kiln shell's Mods page (lane C2 of the in-game UI rebuild, 0.2.0-dev.32.2; DESIGN.md "Reading the screen", "Browsing
// a long library"; plates 01, 07, 12, 15; the mock's style.css .split / .book / .modrow / .listfoot is the pixel reference).
// Two panes on the shell's work area (22 units apart, 1.18 : 1):
//  - the library (a list book): INSTALLED MODS and the installed count, the search with its clear X, the sort and engine
//    selectors (beside the search, or on a line of their own where it would have no room: PlaceFilters), the state tabs, the
//    scroll list of 82-unit rows (icon, name, author · engine, version, state badge) with its rail, the range counter
//    "12–19 of 46" and the menu entries' directory button;
//  - the detail (the framed pane, PageModsDetail.cs).
// Plugged into the shell by its partial method (IKilnPage.cs). Without kiln.ui.widgets (an older kiln-ui.dll) it hands the
// section to today's page (ShellLegacyPages). The rules without drawing are PageModsModel.cs. Render thread only.
using System.Text.Json.Nodes;

#pragma warning disable KILNX033 // the redesign's own use of its experimental surface (widgets, tokens, styled text, icons)

namespace Kiln;

internal static partial class KilnShell
{
    static partial void ModsPage(ref IKilnPage? page) => page = new PageMods();
}

/// <summary>The Mods section of the Kiln shell: the installed library and the selected mod's detail.</summary>
internal sealed partial class PageMods : IKilnPage
{
    // ---- what it reads (the preview and tests set these) ----
    /// <summary>The catalog (the worker's snapshot; never a file read on the render thread).</summary>
    internal Func<CatalogSnapshot> Source = CurrentCatalog;
    private static CatalogSnapshot CurrentCatalog() => ModCatalog.Snapshot(TimeSpan.FromSeconds(2));
    /// <summary>The mods' entries in the menu the player can open where they are.</summary>
    internal Func<IReadOnlyList<GameMenuRow>> MenuSource = () => GameMenuEntries.Listed(GameMenuEntries.List(), GameMenuEntries.Here());
    /// <summary>A Kiln mod has a settings form (its Settings action).</summary>
    internal Func<string, bool> HasSettings = HasSettingsFor;
    /// <summary>The Kiln mods with a launch-time setting saved but not running yet (asked once a second).</summary>
    internal Func<HashSet<string>> RestartSource = () => ModsRules.RestartPending(Config.All.Select(f => (f.ModId, f.Entries)));

    /// <summary>The mods' authors and descriptions (one cache for the session).</summary>
    internal static readonly ModAboutCache About = new();

    /// <summary>The authors and descriptions cache used by this page instance (defaults to <see cref="About"/>; tests may isolate).</summary>
    internal ModAboutCache AboutCache = About;

    private static IDisposable? _reloadSub;

    /// <summary>Subscribes the Mods page caches to hot reloads (<see cref="ModReloadedEvent"/>). Safe to call repeatedly.</summary>
    internal static void StartReloadWatch()
    {
        if (Volatile.Read(ref _reloadSub) is not null) return;
        var saved = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        IDisposable sub;
        try { sub = Events.On<ModReloadedEvent>(OnModReloaded); }
        finally { ModContext.CurrentMod = saved; }
        if (Interlocked.CompareExchange(ref _reloadSub, sub, null) is not null) sub.Dispose();
    }

    internal static void OnModReloaded(ModReloadedEvent e)
    {
        ModCatalog.Invalidate();
        if (e.Cascade.Count == 0) About.InvalidateModIds([e.Id]);
        else About.InvalidateModIds([e.Id, .. e.Cascade]);
    }

    internal static void StopReloadWatchForTests()
    {
        Interlocked.Exchange(ref _reloadSub, null)?.Dispose();
    }

    /// <summary>The route of the menu entries' directory (Back returns to the mod's detail).</summary>
    internal const string EntriesRoute = "entries";

    /// <summary>The route of a mod's detail where it has the page to itself (<see cref="ModsShape.Folded"/>; Back returns to
    /// the list).</summary>
    internal const string DetailRoute = "detail";

    /// <summary>The page's shape on its canvas. <paramref name="Folded"/>: two panes side by side would cut names, so the
    /// list has the page to itself and a mod's detail opens over it. <paramref name="Short"/>: the canvas is low, so the
    /// list goes without its title and the detail without its picture.</summary>
    internal readonly record struct ModsShape(bool Folded, bool Short);

    // a pane narrower than this (times the player's text scale) cuts its names and filters; a page lower than this has room
    // for one row under the full head
    private const float PaneMinW = 420, ShortBelow = 520;

    /// <summary>The shape for a work area of <paramref name="width"/> x <paramref name="height"/> units at the player's text
    /// scale. The sizes a player starts with keep both panes and the full head on every display.</summary>
    internal static ModsShape ShapeOf(float width, float height, float textScale) =>
        new((width - Gutter) * ListShare < PaneMinW * Math.Max(1, textScale), height < ShortBelow);

    // the focus keys the shell remembers per section (IKilnPage: Focused / WantsFocus)
    // (the search is remembered as the list: focusing it again would start typing)
    internal const string FocusList = "mods.list", FocusSort = "mods.sort", FocusEngine = "mods.engine", FocusTabs = "mods.state", FocusPrimary = "mods.primary",
        FocusSettings = "mods.settings", FocusEntries = "mods.entries";

    // the layout in UI units (style.css: .split, .panelhead, .searchline, .tabs, .listwindow, .listfoot). The list's frame is
    // .listwindow's box (10 under the tabs, 24 / 21 in from the sides, down to the foot's rule): the scroll list adds
    // #modrows' own padding (2 / 5) and the rail column inside it (B2's kListPadX / kListPadY, kRailGap)
    internal const float Gutter = 22, ListShare = 1.18f / 2.18f;
    private const float HeadPadX = 33, HeadPadTop = 31, LineX = 30, SearchTop = 108, ControlH = 47,
        TabsX = 31, TabsTop = 168, TabsH = 47, ListTop = 225, ListLeft = 24, ListRight = 21, FootH = 60,
        CounterSize = 19, FootSize = 17;
    // a short page: the search this far from the panel's top, where the title was
    private const float ShortSearchTop = 16;
    // a selector: the room before it, its least width, and its box beside its words (kiln.ui.widgets' dropdown: 13 units
    // before them, the chevron's 26 after, and rounding); the Settings and Keys pages' sort selector too (ModListSort)
    internal const float SelectGap = 12, SelectMinW = 152, SelectChrome = 42;
    // the least width the search is left with on the selectors' line (times the player's text scale above 1, and never
    // less than its hint takes), and what a search box takes beside its words: the magnifier and the padding
    private const float SearchMinW = 220, SearchChrome = 14 + 15 + 12 + 14;  // t_search: padding, magnifier, gap, padding

    /// <summary>Where the search, the two selectors, the state tabs and the list's top are, in units from the panel's corner.</summary>
    internal readonly record struct FilterPlaces(PageRect Search, PageRect Sort, PageRect Engine, PageRect Tabs, float List);

    /// <summary>The filters of a library panel <paramref name="width"/> units wide, whose selectors' widest words are
    /// <paramref name="sortText"/> and <paramref name="engineText"/> units wide: on one line (plate 01) while the search keeps
    /// room to type in, else (a small canvas, large text, a language of long words) the selectors on a line of their own
    /// under it, sharing what is left equally, and what follows that much lower.</summary>
    internal static FilterPlaces PlaceFilters(float width, float sortText, float engineText, float textScale, bool noTitle = false,
        float hintText = 0)
    {
        float sortW = Math.Max(SelectMinW, sortText + SelectChrome), engineW = Math.Max(SelectMinW, engineText + SelectChrome);
        float up = noTitle ? SearchTop - ShortSearchTop : 0, top = SearchTop - up;
        float line = width - 2 * LineX, searchW = line - sortW - engineW - 2 * SelectGap, drop = 0, selectY = top;
        if (searchW < Math.Max(SearchMinW * Math.Max(1, textScale), hintText > 0 ? hintText + SearchChrome : 0))
        {
            searchW = line;
            drop = ControlH + SelectGap;
            selectY += drop;
            var share = (line - SelectGap - sortW - engineW) / 2;
            sortW = Math.Clamp(sortW + share, 0, Math.Max(0, line - SelectGap));
            engineW = Math.Max(0, line - SelectGap - sortW);
        }
        var engineX = width - LineX - engineW;
        return new FilterPlaces(new PageRect(LineX, top, searchW, ControlH), new PageRect(engineX - SelectGap - sortW, selectY, sortW, ControlH),
            new PageRect(engineX, selectY, engineW, ControlH), new PageRect(TabsX, TabsTop - up + drop, width - 2 * TabsX, TabsH),
            ListTop - up + drop);
    }

    private readonly ModsLibrary _lib = new();
    private readonly UiScrollList _list = new();
    private readonly LiveFacts _facts;
    private IReadOnlyList<GameMenuRow> _menuRows = [];
    private ulong _menuFrame;
    private long _wantedVersion = long.MinValue;
    // how often the open page looks whether a manifest changed, as the mods' pictures are looked at
    private const long AboutLookMs = 2000;
    private long _aboutLookedMs = long.MinValue;
    private UiTokens _t = UiGameLook.Tokens;
    private float _s = 1;

    // focus and keys this frame
    private bool _focusRow, _focusSort, _focusEngine, _focusTabs, _focusEntries;
    private bool _searchFocused, _searchTyping, _selectorOpen, _navWasVisible, _detailFocused;
    private ModsShape _shape;
    private bool _openDetail;  // asked to open on a mod: where the page is folded, its detail

    internal const double DoubleClickMs = 500;
    private string? _lastClickKey;
    private double _lastClickMs = double.NegativeInfinity;

    /// <summary>The library's model (tests, the preview).</summary>
    internal ModsLibrary Library => _lib;

    // what the page drew last (read by ShroudForge's key from its own thread: Shows)
    private volatile bool _drawsItself, _inDirectory;

    /// <summary>Whether the shell's Mods page shows the engine selector on <paramref name="engine"/>'s group (its list, not
    /// the menu entries' directory), for ShroudForge's key (F9: open on ShroudForge, close when that is what shows); null
    /// when the redesign's page is not what draws the Mods section (an older kiln.ui, a fault: today's page answers). The
    /// caller checks that the shell shows the Mods section. Any thread.</summary>
    internal static bool? Shows(string engine) =>
        KilnShell.PageFor(ShellSection.Mods) is PageMods { _drawsItself: true } p ? p.ShowsEngine(engine) : null;

    /// <summary>This page's library is on <paramref name="engine"/>'s group and shows its list.</summary>
    internal bool ShowsEngine(string engine) => !_inDirectory && _lib.Engine == ModsRules.GroupOf(engine);

    /// <summary>Tests: the page drew itself (kiln.ui.widgets here) and showed its list; false: it handed the section to
    /// today's page.</summary>
    internal void DrewForTests(bool drew = true) => (_drawsItself, _inDirectory) = (drew, false);

    /// <summary>Tests: this frame's drawing left the focus on the search box.</summary>
    internal void SearchFocusedForTests(bool focused = true) => _searchFocused = focused;

    /// <summary>The library's scroll list (the preview reads where it is).</summary>
    internal UiScrollList ScrollList => _list;

    /// <summary>Where the rows' list was drawn last, screen pixels (its rail at the right end; the preview drives it).</summary>
    internal PageRect ListRect { get; private set; }

    public ShellSection Section => ShellSection.Mods;

    public int Badge => 0;

    private static IKilnPage Legacy => ShellLegacyPages.For(ShellSection.Mods);

    public PageMods() => _facts = new LiveFacts(this);

    /// <summary>Asks the sources again at the next frame (the menu entries, the settings forms, the restart facts): the
    /// preview's scenes after they set their own.</summary>
    internal void Invalidate()
    {
        _menuFrame = 0;
        _hasSettings.Clear();
        _facts.Invalidate();
    }

    // ---- IKilnPage ----

    public void Draw(UiDraw ui, ShellPageContext ctx)
    {
        if (!UiWidgets.Available)
        {
            _drawsItself = false;
            ClearClick();
            Legacy.Draw(ui, ctx);  // an older kiln-ui.dll: today's page, as the shell would show it
            return;
        }
        if (ctx.Entry != ShellEntry.None) ClearClick();
        _drawsItself = true;
        _inDirectory = ctx.Route == EntriesRoute;
        _t = UiGameLook.Tokens;
        _s = ctx.Scale > 0 ? ctx.Scale : 1;
        var opening = ctx.Entry is ShellEntry.Opened or ShellEntry.Switched or ShellEntry.Requested;
        if (opening && Source == CurrentCatalog) ModCatalog.Invalidate();
        var snap = Source();
        // Authors and descriptions, read on a worker: every manifest by its content when the page opens (the engines without
        // a reload event have no other moment for it), a new mod's as it comes, and every two seconds those that changed.
        if (opening) AboutCache.InvalidateAll();
        if (snap.Version != _wantedVersion)
        {
            _wantedVersion = snap.Version;
            AboutCache.Want(snap.Mods);
        }
        var now = NowMs();
        if (now - _aboutLookedMs is < 0 or >= AboutLookMs)
        {
            _aboutLookedMs = now;
            AboutCache.Refresh();
        }
        _facts.Refresh(ui.FrameNumber);
        if (_menuFrame == 0 || ui.FrameNumber - _menuFrame >= 15 || ui.FrameNumber < _menuFrame)
        {
            try { _menuRows = MenuSource(); }
            catch (Exception) { _menuRows = []; }
            _menuFrame = Math.Max(1, ui.FrameNumber);
        }
        _lib.Update(snap, _facts);
        var c = ctx.Content;
        _shape = ShapeOf(c.Width / _s, c.Height / _s, _t.TextScale);
        // opened on a mod where the detail has the page to itself: that detail
        if (_openDetail && _shape.Folded && ctx.Route.Length == 0) ctx.Push(DetailRoute);
        _openDetail = false;
        // the canvas grew while a detail had the page (the player's sizes): both panes show it again
        if (!_shape.Folded && ctx.Route == DetailRoute) ctx.PopToRoot();
        if (ctx.Route != EntriesRoute && _lib.Selected is { } sel) ctx.SyncDetail(DetailOf(sel.Mod));
        TakeFocus(ctx);
        if (_shape.Folded) DrawFolded(ui, ctx, c, snap);
        else DrawPanes(ui, ctx, c, snap);
        _navWasVisible = ctx.NavVisible;
        // a ShroudForge setting's text field or shortcut capture in the detail has the keyboard: Esc / B, Q / E, LB / RB and
        // X wait (today's page asks the same: ModManagerPage.Typing)
        if (ShroudForgeUi.FieldActive(ui.FrameNumber)) ctx.HoldKeys();
        Shortcuts(ui, ctx);
    }

    // The list and the selected mod's detail side by side
    private void DrawPanes(UiDraw ui, ShellPageContext ctx, PageRect c, CatalogSnapshot snap)
    {
        var listW = MathF.Floor((c.Width - U(Gutter)) * ListShare);
        var list = new PageRect(c.X, c.Y, listW, c.Height);
        var detail = new PageRect(c.X + listW + U(Gutter), c.Y, c.Width - listW - U(Gutter), c.Height);
        // ImGui restores the current item's child when it is submitted, cancelling any earlier
        // focus request in the other pane. Submit the departure pane first in either direction.
        var returning = _detailFocused && ctx.Entry == ShellEntry.None && CanMoveBetweenPanes(ctx) &&
            (ui.KeyPressed(UiKey.Left) || ui.KeyPressed(UiKey.GamepadDpadLeft));
        _detailFocused = _searchFocused = false;
        if (returning)
        {
            DrawDetail(ui, ctx, detail, snap);
            if (_detailFocused) _focusRow = true;
        }
        DrawLibrary(ui, ctx, list, snap);
        if (!returning) DrawDetail(ui, ctx, detail, snap);
    }

    // One pane at a time, the page's whole width: the list, or over it the detail (or the menu entries' directory)
    private void DrawFolded(UiDraw ui, ShellPageContext ctx, PageRect c, CatalogSnapshot snap)
    {
        // Left on the detail goes back to the list, as it moves there between two panes
        var back = ctx.Route == DetailRoute && _detailFocused && ctx.Entry == ShellEntry.None && !ctx.ModalUp && !ctx.HoldsKeys &&
                   !UiWidgets.Input.TextActive && (ui.KeyPressed(UiKey.Left) || ui.KeyPressed(UiKey.GamepadDpadLeft));
        _detailFocused = _searchFocused = false;
        if (ctx.Route.Length == 0) DrawLibrary(ui, ctx, c, snap);
        else
        {
            ClearClick();
            _selectorOpen = _searchTyping = false;
            DrawDetail(ui, ctx, c, snap);
        }
        if (!back) return;
        ctx.PopToRoot();
        _focusRow = true;
    }

    // Where the page is folded: the mod's detail over the list, its main action focused
    private void OpenDetail(ShellPageContext ctx, CatalogMod mod)
    {
        ctx.Push(DetailRoute);
        ctx.AnchorDetail(DetailOf(mod));
        _focusPrimary = true;
    }

    // Nothing of the page's own is open for Back to close: the search box and the detail pane are only where the focus is,
    // and Back never just moves the focus (GitHub kiln#182). The shell pops the menu entries' directory (EntriesRoute: the
    // mod's detail again), else closes. A search being typed in has Esc / B itself (the box clears its term, then leaves:
    // UiWidgets.HeldBack); X / Square clears a term from the focused box.
    public bool Back(ShellPageContext ctx) => !UiWidgets.Available && Legacy.Back(ctx);

    public void Hidden()
    {
        ClearClick();
        _navWasVisible = _detailFocused = false;
        _copiedKey = null;
    }

    public void Hints(ShellHintList hints, ShellPageContext ctx)
    {
        if (!UiWidgets.Available)
        {
            Legacy.Hints(hints, ctx);
            return;
        }
        // the mock's order: keyboard Search, Scroll, Settings; controller Scroll, Search, Settings (footer())
        var search = KilnText.T("shell.hints.search");
        var scroll = KilnText.T("shell.hints.scroll");
        if (ctx.Device == ShellDevice.Gamepad) hints.Add(ShellHintAction.Scroll, scroll).Add(ShellHintAction.Search, search);
        else hints.Add(ShellHintAction.Search, search).Add(ShellHintAction.Scroll, scroll);
        if (ctx.Route != EntriesRoute && SettingsOf(_lib.Selected) is not null)
            hints.Add(ShellHintAction.Alt, KilnText.T("modspage.detail.settings"), "S");
    }

    public bool Open(string target, ShellPageContext ctx)
    {
        if (!ModsRules.TryParseTarget(target, out var engine, out var mod)) return false;
        if (!UiWidgets.Available)
        {
            // today's page takes the request itself when it draws
            ModManagerHost.Page.Request(engine is null ? EngineFilter.All : new EngineFilter(engine), mod);
            return true;
        }
        using (ctx.Nav.BatchNavigation())
        {
            if (ctx.Route.Length > 0) ctx.PopToRoot();
            _lib.Want(engine, mod);
            if (mod is not null) ctx.VisitDetail(engine is null ? "mod:" + mod : "engine:" + engine + ";mod:" + mod);
        }
        _openDetail = mod is not null;
        _focusRow = true;
        ClearClick();
        return true;
    }

    public bool IsValidLocation(string route, string? detail)
    {
        if (detail is null || !ModsRules.TryParseTarget(detail, out var engine, out var mod) || mod is null) return true;
        var snap = Source();
        if (ReferenceEquals(snap, CatalogSnapshot.Empty) && ModCatalog.Loading) return true;
        if (snap.Version == 0 && snap.Mods.Count == 0) return true;  // no catalog loaded yet (e.g. unit test without catalog)
        return snap.Mods.Any(m => m.Is(engine, mod));
    }

    public void RestoreDetail(string? detail, ShellPageContext ctx)
    {
        if (detail is null || !ModsRules.TryParseTarget(detail, out var engine, out var mod) || mod is null) return;
        for (var i = 0; i < _lib.Rows.Count; i++)
        {
            var m = _lib.Rows[i].Mod;
            if (m.Is(engine, mod))
            {
                _lib.SelectIndex(i);
                _focusRow = true;
                return;
            }
        }
        _lib.Want(null, mod);
        _focusRow = true;
    }

    private static string DetailOf(CatalogMod m) => "engine:" + m.Engine + ";mod:" + m.Id;

    // ---- focus ----

    // On a short list ImGui can score a rail item closer than the detail's action at the foot
    // of the opposite pane. Link the two focus targets without activating either of them.
    private bool CanMoveBetweenPanes(ShellPageContext ctx) =>
        ctx.Nav.IsOpen && ctx.Section == ShellSection.Mods && ctx.Route.Length == 0 &&
        !ctx.ModalUp && !ctx.HoldsKeys && !_searchFocused && !_selectorOpen && !UiWidgets.Input.TextActive;

    private void DetailFocused(ShellPageContext ctx)
    {
        _detailFocused = true;
        ctx.Focused(FocusPrimary);
    }

    private void TakeFocus(ShellPageContext ctx)
    {
        if (ctx.WantsFocus(FocusList)) _focusRow = true;
        else if (ctx.WantsDefaultFocus())
        {
            if (ctx.Route == DetailRoute) _focusPrimary = true;
            else _focusRow = true;
        }
        if (ctx.WantsFocus(FocusSort)) _focusSort = true;
        if (ctx.WantsFocus(FocusEngine)) _focusEngine = true;
        if (ctx.WantsFocus(FocusTabs)) _focusTabs = true;
        if (ctx.WantsFocus(FocusPrimary)) _focusPrimary = true;
        if (ctx.WantsFocus(FocusSettings)) _focusSettings = true;
        if (ctx.WantsFocus(FocusEntries)) _focusEntries = true;
        // no row to focus: ImGui's own default; while the first list is still being read (ShroudForge's F9 at the first
        // open) the row is focused once it is there
        if (_focusRow && _lib.Rows.Count == 0 && !(_lib.Total == 0 && ModCatalog.Loading)) _focusRow = false;
    }

    // S on the keyboard, X / Square on a controller: the selected mod's settings (not while the search has the focus:
    // X clears it there)
    private void Shortcuts(UiDraw ui, ShellPageContext ctx)
    {
        // nothing while the shell's confirmation is up (it has the input; Letter already says no then), a selector's
        // list is open, or the page holds the keys (a ShroudForge field typed in)
        if (ctx.ModalUp || ctx.HoldsKeys || _searchFocused || _selectorOpen || ctx.Route == EntriesRoute ||
            SettingsOf(_lib.Selected) is not { } owner) return;
        if (ctx.Letter('S') || ui.KeyPressed(UiKey.GamepadX)) OpenSettings(ctx, owner);
    }

    // The Settings page's owner of a row's mod (a Kiln mod with a settings form, or an EMF mod with a setting of its own), or
    // null. A pair's is its Kiln part's form; a mod whose Kiln part has none keeps its own.
    internal string? SettingsOf(ModsRow? row)
    {
        if (row is null) return null;
        if (row.Mod.Companion is { } part && SafeHasSettings(part.Id)) return SettingsOwners.IdOf(part.Id);
        var m = row.Mod;
        return m.Engine is "kiln" or "emf" && SafeHasSettings(m.Id) ? SettingsOwners.IdOf(m.Id) : null;
    }

    private readonly Dictionary<string, (bool Has, ulong Frame)> _hasSettings = new(StringComparer.Ordinal);

    // UiEngine.HasSettingsFor walks the registered configs and pages: asked again every 30 frames, not every call
    private bool SafeHasSettings(string id)
    {
        var frame = _facts.Frame;
        if (_hasSettings.TryGetValue(id, out var last) && frame >= last.Frame && frame - last.Frame < 30) return last.Has;
        bool has;
        try { has = HasSettings(id); }
        catch (Exception) { has = false; }
        _hasSettings[id] = (has, frame);
        return has;
    }

    private void OpenSettings(ShellPageContext ctx, string owner)
    {
        if (ctx.Route != EntriesRoute && _lib.Selected is { } sel) ctx.AnchorDetail(DetailOf(sel.Mod));
        ctx.Go(ShellSection.Settings, "owner:" + owner);
    }

    // the Settings page's one definition (typed configs, Ui.AddConfigPage pages and settings action rows: SettingsOwners.Has)
    private static bool HasSettingsFor(string modId) => UiEngine.HasSettingsFor(modId);

    private void ClearClick()
    {
        _lastClickKey = null;
        _lastClickMs = double.NegativeInfinity;
    }

    // A mouse double-click on a mod row opens that mod's Settings page when it has one (pointer activations only; keyboard
    // or controller navigation and clicks behind a modal only select or ignore).
    private bool IsRowDoubleClick(UiDraw ui, ShellPageContext ctx, in UiWidgetState st, string key)
    {
        if (ctx.ModalUp || _selectorOpen || ctx.Device == ShellDevice.Gamepad || ctx.NavVisible ||
            st.Active || ui.KeyPressed(UiKey.Enter) || !PointerOverRow(ui, st))
        {
            ClearClick();
            return false;
        }
        var now = ctx.NowMs;
        if (!double.IsFinite(now))
        {
            ClearClick();
            return false;
        }
        if (string.Equals(_lastClickKey, key, StringComparison.Ordinal) &&
            now >= _lastClickMs && now - _lastClickMs <= DoubleClickMs)
        {
            ClearClick();
            return true;
        }
        _lastClickKey = key;
        _lastClickMs = now;
        return false;
    }

    private static bool PointerInRowBounds(UiDraw ui, in UiWidgetState st) =>
        st.Width > 0 && st.Height > 0 &&
        ui.Pointer is { } p && p.X >= st.MinX && p.X <= st.MaxX && p.Y >= st.MinY && p.Y <= st.MaxY;

    private static bool PointerOverRow(UiDraw ui, in UiWidgetState st) =>
        st.Hovered && PointerInRowBounds(ui, st);

    // ---- the library ----

    private float U(float units) => units * _s;

    // The cursor of the current window at (x, y) screen pixels.
    private static void Place(UiDraw ui, float x, float y)
    {
        var c = ui.Cursor;
        ui.SetCursor(x - c.WindowX, y - c.WindowY + c.ScrollY);
    }

    private void DrawLibrary(UiDraw ui, ShellPageContext ctx, PageRect r, CatalogSnapshot snap)
    {
        Place(ui, r.X, r.Y);
        if (!ui.BeginGamePanel("##kiln.mods.library", UiPanelStyle.Book, r.Width / _s, r.Height / _s))
        {
            ClearClick();
            return;
        }
        try
        {
            if (!_shape.Short) Head(ui, r);
            var top = Filters(ui, ctx, r, snap);
            var list = new PageRect(r.X + U(ListLeft), r.Y + U(top), r.Width - U(ListLeft + ListRight), Math.Max(0, r.Height - U(top + FootH)));
            ListRect = list;
            Place(ui, list.X, list.Y);
            if (ui.BeginChild("##kiln.mods.rows", list.Width, list.Height, UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse))
            {
                if (_lib.Rows.Count == 0)
                {
                    ClearClick();
                    Empty(ui, ctx, list);
                }
                else Rows(ui, ctx);
            }
            else ClearClick();
            ui.EndChild();
            Foot(ui, ctx, r);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    // INSTALLED MODS and "46 mods" on its baseline; where the two don't fit side by side the count goes (the list's foot
    // says "of 46"), and a title too wide even alone is drawn smaller
    private void Head(UiDraw ui, PageRect r)
    {
        var title = KilnText.T("modspage.title");
        var room = r.Width - 2 * U(HeadPadX);
        var wide = Measure(ui, title, GameTextStyle.UiScreenTitle).W;
        // (a size given is not scaled by the player's text size; the style's own is)
        var size = wide <= room ? 0
            : TextFit.SizeFor(wide, room, _t.TypeOf(GameTextStyle.UiScreenTitle).Size * (_t.TextScale > 0 ? _t.TextScale : 1), 26);
        var (tw, th) = Measure(ui, title, GameTextStyle.UiScreenTitle, size);
        // the title's line box starts above its capitals (the font's ascent): 7 units up puts the capitals where
        // .panelhead's 31-unit padding puts them in the mock; the count shares its baseline
        var ty = r.Y + U(HeadPadTop - 7);
        Text(ui, r.X + U(HeadPadX), ty, title, GameTextStyle.UiScreenTitle, size);
        var count = CountText();
        var (cw, ch) = Measure(ui, count, GameTextStyle.UiSecondary, CounterSize);
        if (tw + U(16) + cw <= room)
            Text(ui, r.Right - U(HeadPadX) - cw, ty + th - ch - U(4), count, GameTextStyle.UiSecondary, CounterSize, UiToken.CaptionGold);
    }

    private readonly UiHint[] _legend = new UiHint[1];
    private int _labelsGeneration = int.MinValue;
    private string[] _engines = [], _tabs = [], _sorts = [];

    private void Labels()
    {
        if (_labelsGeneration == KilnText.Generation) return;
        _labelsGeneration = KilnText.Generation;
        _engines = [KilnText.T("modspage.engines.all"), "Kiln", "ShroudForge", "EML", "XHL", KilnText.T("modspage.engines.other")];
        _sorts = ModListSort.Labels();
        _tabs = [KilnText.T("modspage.state.all"), KilnText.T("modspage.state.on"), KilnText.T("modspage.state.off"),
            KilnText.T("modspage.state.error"), KilnText.T("modspage.state.restart")];
    }

    // The search with its clear X, the sort and engine selectors and the state tabs: they stay put while the list scrolls.
    // Answers where the list begins (units from the panel's top).
    private float Filters(UiDraw ui, ShellPageContext ctx, PageRect r, CatalogSnapshot snap)
    {
        Labels();
        // the words at the style's own size and the player's text scale, as the boxes draw them
        float sortText = 0, engineText = 0;
        foreach (var e in _sorts) sortText = Math.Max(sortText, Measure(ui, e, GameTextStyle.UiControl).W);
        foreach (var e in _engines) engineText = Math.Max(engineText, Measure(ui, e, GameTextStyle.UiControl).W);
        var hint = KilnText.T("modspage.search");
        var at = PlaceFilters(r.Width / _s, sortText / _s, engineText / _s, _t.TextScale, _shape.Short,
            Measure(ui, hint, GameTextStyle.UiPlaceholder).W / _s);
        void Next(PageRect p) => ui.PlaceNextWidget(r.X + U(p.X), r.Y + U(p.Y), r.X + U(p.Right), r.Y + U(p.Bottom));

        var search = _lib.Search;
        Next(at.Search);
        ui.SearchField("##kiln.mods.search", ref search, hint);
        var st = ui.LastWidget;
        // (typed in, the box has Esc / B and the shell waits by itself: UiWidgets.HeldBack; only focused with a term, Back
        // clears it: Back)
        if (st.Focused || st.Active)
        {
            _searchFocused = true;
            ctx.Focused(FocusList);
        }
        if (st.Clicked || st.Active || st.Changed) ClearClick();
        _searchTyping = st.Active;

        // the order of the list (the filters and the selected mod stay; the mod is brought into view)
        var sort = (int)_lib.Sort;
        Next(at.Sort);
        if (_focusSort)
        {
            ui.FocusKeyboardHere();
            _focusSort = false;
        }
        ui.Dropdown("##kiln.mods.sort", ref sort, _sorts);
        st = ui.LastWidget;
        _selectorOpen = st.Active;  // a selector's list is open: Esc / B close it (the shell waits by itself), X / S wait (Shortcuts)
        if (st.Clicked || st.Active || st.Changed || st.Cancelled) ClearClick();
        if (st.Focused) ctx.Focused(FocusSort);

        var engine = (int)_lib.Engine;
        Next(at.Engine);
        if (_focusEngine)
        {
            ui.FocusKeyboardHere();
            _focusEngine = false;
        }
        ui.Dropdown("##kiln.mods.engine", ref engine, _engines);
        st = ui.LastWidget;
        _selectorOpen |= st.Active;
        if (st.Clicked || st.Active || st.Changed || st.Cancelled) ClearClick();
        if (st.Focused) ctx.Focused(FocusEngine);

        var tab = (int)_lib.Tab;
        Next(at.Tabs);
        if (_focusTabs)
        {
            ui.FocusKeyboardHere();
            _focusTabs = false;
        }
        ui.TabStrip("##kiln.mods.state", _tabs, ref tab);
        st = ui.LastWidget;
        if (st.Clicked || st.Changed) ClearClick();
        if (st.Focused) ctx.Focused(FocusTabs);

        var e2 = Enum.IsDefined((ModsEngine)engine) ? (ModsEngine)engine : ModsEngine.All;
        var t2 = Enum.IsDefined((ModsStateTab)tab) ? (ModsStateTab)tab : ModsStateTab.All;
        var changed = _lib.SetSort((ModsSort)sort);
        if (_lib.SetFilters(search, e2, t2) || changed)
        {
            ClearClick();
            _lib.Update(snap, _facts);  // this frame's list shows the new matches, in the new order
        }
        return at.List;
    }

    // The rows in view (UiScrollList: the rail, the fades, the arrows and the selection following free scrolling).
    private void Rows(UiDraw ui, ShellPageContext ctx)
    {
        var rows = _lib.Rows;
        if (_lib.TakeTop()) _list.ScrollToTop();
        _list.Selected = _lib.SelectedIndex;
        if (_lib.TakeReveal() || _focusRow) _list.Reveal();
        if (!_list.Begin(ui, "kiln.mods.library", rows.Count, _t.Metric(UiMetric.LibraryRow)))
        {
            ClearClick();
            return;
        }
        if (ctx.ModalUp || _selectorOpen || ctx.Device == ShellDevice.Gamepad || ctx.NavVisible) ClearClick();
        var focused = false;
        var rowClicked = false;
        var pendingRowKept = false;
        foreach (var i in _list.Visible)
        {
            if ((uint)i >= (uint)rows.Count) break;
            var row = rows[i];
            if (_focusRow && _searchTyping) _focusRow = false;  // never taken from the search box being typed in
            if (_focusRow && i == _lib.SelectedIndex)
            {
                ui.FocusKeyboardHere();
                _focusRow = false;
            }
            var content = new UiRowContent
            {
                Title = row.Title, Subtitle = row.Subtitle, Trailing = row.Version, Badge = row.Badge, Tone = row.Tone,
                Icon = IconOf(row.Mod),  // the rows in view only: a texture is made the first time a row shows
            };
            var clicked = ui.ListRow(row.Key, content, new UiWidgetOptions { Selected = i == _list.Selected });
            var st = ui.LastWidget;
            if (clicked)
            {
                rowClicked = true;
                _list.Selected = i;
                _lib.SelectIndex(i);
                if (_shape.Folded) OpenDetail(ctx, row.Mod);
                else
                {
                    ctx.VisitDetail(DetailOf(row.Mod));
                    if (IsRowDoubleClick(ui, ctx, st, row.Key) && SettingsOf(row) is { } owner)
                        OpenSettings(ctx, owner);
                }
            }
            else if (string.Equals(_lastClickKey, row.Key, StringComparison.Ordinal))
            {
                if (PointerInRowBounds(ui, st)) pendingRowKept = true;
                else ClearClick();
            }
            if (st.Focused) focused = true;
        }
        _list.End();
        if (!rowClicked && (_list.SelectionMoved || _list.Selected != _lib.SelectedIndex ||
                (_lastClickKey is not null && !pendingRowKept)))
            ClearClick();
        if (_list.SelectionMoved || _list.Selected != _lib.SelectedIndex) _lib.SelectIndex(_list.Selected);
        if (focused || _list.Focused) ctx.Focused(FocusList);
        // Let ImGui reveal its cursor on the first direction after pointer input. A focus request
        // replaces the move and deliberately preserves a hidden cursor.
        if (focused && _navWasVisible && !rowClicked && CanMoveBetweenPanes(ctx) &&
            (ui.KeyPressed(UiKey.Right, claim: true) || ui.KeyPressed(UiKey.GamepadDpadRight, claim: true)))
        {
            if (_shape.Folded && _lib.Selected is { } chosen) OpenDetail(ctx, chosen.Mod);
            _focusPrimary = true;
        }
    }

    /// <summary>A mod's picture for Kiln's own pages: its icon, or its engine's emblem (null without an overlay).</summary>
    internal static UiImage? IconOf(CatalogMod m)
    {
        try { return ModIcons.Image(m.Icon ?? ModIcons.Default(m.Engine)); }
        catch (Exception) { return null; }
    }

    // No rows: the list is being read, nothing is installed, or the filters leave nothing (with Clear filters).
    private void Empty(UiDraw ui, ShellPageContext ctx, PageRect r)
    {
        string title, hint;
        var clear = false;
        if (_lib.Total == 0)
        {
            var loading = ModCatalog.Loading;
            title = loading ? KilnText.T("mods.empty.loading") : KilnText.T("mods.empty.none");
            hint = loading ? "" : KilnText.T("mods.empty.none_hint");
        }
        else
        {
            title = KilnText.T("modspage.empty.no_match");
            hint = KilnText.T("modspage.empty.no_match_hint");
            clear = _lib.Filtered;
        }
        // .empty's 34 inside #modrows' padding (2 / 5); on the right 34 and the rail's column clear (as before the list's
        // frame became .listwindow's box: the same place on screen)
        var x = r.X + U(5 + 34);
        var w = r.Width - U(76);
        var y = r.Y + U(2 + 34);
        y += Paragraph(ui, x, y, w, title, GameTextStyle.UiSubsection, 0, UiToken.Ink);
        if (hint.Length > 0) y += U(12) + Paragraph(ui, x, y + U(12), w, hint, GameTextStyle.UiBody, 21, UiToken.Sub);
        if (!clear) return;
        Place(ui, x, y + U(24));
        if (ui.ActionButton(KilnText.T("modspage.empty.clear") + "##kiln.mods.clear", UiButtonKind.Primary))
        {
            _lib.ClearFilters();
            _focusRow = true;
        }
        if (ui.LastWidget.Focused) ctx.Focused(FocusList);
    }

    // The range counter on the left; on the right the menu entries' directory (when mods added entries here), the scroll
    // legend while the list is scrolled, else where the mods are.
    private void Foot(UiDraw ui, ShellPageContext ctx, PageRect r)
    {
        var y = r.Bottom - U(FootH);
        float x0 = r.X + U(LineX), x1 = r.Right - U(LineX);
        ui.DrawRect(UiLayer.Window, x0, y, x1, y + MathF.Max(1, U(_t.Metric(UiMetric.Hairline))), _t[UiToken.Rule]);
        var range = Range();
        var (_, rh) = Measure(ui, range, GameTextStyle.UiSecondary, FootSize);
        var mid = y + U(27);  // .listfoot: 17 units over the text, 18 under
        Text(ui, x0, mid - rh / 2, range, GameTextStyle.UiSecondary, FootSize, UiToken.Muted);

        if (DirectoryWanted())
        {
            var label = KilnText.T("modspage.list.entries", ("count", _menuRows.Count));
            var bw = Measure(ui, label, GameTextStyle.UiButton).W + U(2 * _t.Metric(UiMetric.ButtonEdge) + 16);
            var bh = U(_t.Metric(UiMetric.ButtonHeight) * 0.8f);
            ui.PlaceNextWidget(x1 - bw, mid - bh / 2, x1, mid + bh / 2);
            if (_focusEntries)
            {
                ui.FocusKeyboardHere();
                _focusEntries = false;
            }
            if (ui.ActionButton(label + "##kiln.mods.entries", UiButtonKind.Secondary, new UiWidgetOptions { Compact = true }) &&
                ctx.Route != EntriesRoute)
                ctx.Push(EntriesRoute);
            if (ui.LastWidget.Focused) ctx.Focused(FocusEntries);  // Back from the directory comes back here
            return;
        }
        if (_lib.Rows.Count > 0 && !_list.Fits && !_list.AtTop)
        {
            // plate 15: "Wheel / (R) Scroll list", right-aligned (the hint bar right-aligns in its place)
            _legend[0] = new UiHint(UiHintAction.Scroll, KilnText.T("modspage.list.scroll"), KilnText.T("modspage.list.wheel"));
            ui.PlaceNextWidget(x0 + (x1 - x0) / 2, mid - U(15), x1, mid + U(15));
            ui.HintBar(_legend);
            return;
        }
        var device = KilnText.T("modspage.list.device");
        var (dw, dh) = Measure(ui, device, GameTextStyle.UiSecondary, FootSize);
        Text(ui, x1 - dw, mid - dh / 2, device, GameTextStyle.UiSecondary, FootSize, UiToken.Muted);
    }

    // The menu entries' directory is for the entries no mod's detail offers: one the game's menu does not show now (its
    // mode, or its mod hid it), one of a native plugin or Kiln's own, one whose mod is not listed here (DESIGN.md
    // "Information architecture": retain the entry directory for hidden main/pause actions).
    private bool DirectoryWanted()
    {
        if (_menuRows.Count == 0) return false;
        var kiln = _lib.KilnNames;
        foreach (var e in _menuRows)
            if (!e.Drawn || e.Mod is null || !kiln.Contains(e.Mod)) return true;
        return false;
    }

    // The range counter and the installed count, made again only when what they say changed (not a string a frame).
    private (int First, int Last, int Count, int Text) _rangeOf = (int.MinValue, 0, 0, 0);
    private (int Total, int Text) _countOf = (int.MinValue, 0);
    private string _range = "", _count = "";

    private string Range()
    {
        int first = -1, last = -1, n = _lib.Rows.Count;
        if (n > 0) (first, last) = (_list.Visible.First, _list.Visible.Last);
        var of = (first, last, n, KilnText.Generation);
        if (of != _rangeOf) (_rangeOf, _range) = (of, ModsRules.RangeText(first, last, n));
        return _range;
    }

    private string CountText()
    {
        var of = (_lib.Total, KilnText.Generation);
        if (of != _countOf) (_countOf, _count) = (of, KilnText.Plural("modspage.count", _lib.Total));
        return _count;
    }

    // ---- text ----

    private readonly Dictionary<(GameTextStyle, UiToken), UiTokenOverride> _inks = [];
    private uint _inksRevision = uint.MaxValue;

    // Styled text in another colour token than its style's (a cached token override for the pair).
    private void Text(UiDraw ui, float x, float y, string text, GameTextStyle style, float size = 0, UiToken? ink = null,
        TextAlign align = TextAlign.Left)
    {
        if (string.IsNullOrEmpty(text)) return;
        var type = _t.TypeOf(style);
        if (ink is not { } k || k == type.Color)
        {
            ui.StyledText(x, y, text, style, size, align);
            return;
        }
        if (_t.Revision != _inksRevision)
        {
            _inks.Clear();
            _inksRevision = _t.Revision;
        }
        if (!_inks.TryGetValue((style, k), out var o))
            _inks[(style, k)] = o = new UiTokenOverride().SetType(style, type with { Color = k });
        using (ui.TokenOverride(o)) ui.StyledText(x, y, text, style, size, align);
    }

    private static (float W, float H) Measure(UiDraw ui, string text, GameTextStyle style, float size = 0) =>
        ui.MeasureStyledText(text, style, size);

    // One line's advance of a style at a size (its line height), in pixels.
    private float LineHeight(UiDraw ui, GameTextStyle style, float size)
    {
        var type = _t.TypeOf(style);
        var units = (size > 0 ? size : type.Size) * (type.LineHeight > 0 ? type.LineHeight : 1.2f);
        return Math.Max(U(units), Measure(ui, "Ag", style, size).H);
    }

    private readonly Dictionary<(string Text, GameTextStyle Style, float Size, int Width, int Whole), string[]> _wraps = [];

    // what one frame may wrap with room to spare (a mod's status lines and requirements are a paragraph each; WHAT'S NEW lists up to
    // 64 versions' notes, 32 KiB of text in all, one paragraph a note), so a long detail does not empty the cache every frame
    internal const int WrapsKept = 2048;

    // `text` broken into lines no wider than `width` pixels (its own line breaks kept; a word wider than the line is cut),
    // made once per text, style, width and the text's whole measured width (another font, size or text scale: made again;
    // the game's faces arrive a few frames after the first one).
    private string[] Wrap(UiDraw ui, string text, GameTextStyle style, float size, float width)
    {
        var key = (text, style, size, (int)width, (int)MathF.Round(Measure(ui, text, style, size).W * 4));
        if (_wraps.TryGetValue(key, out var hit)) return hit;
        if (_wraps.Count >= WrapsKept) _wraps.Clear();  // bounded: a font, size or scale change leaves the old ones here
        var lines = new List<string>();
        foreach (var para in text.Split('\n'))
        {
            var line = "";
            foreach (var each in para.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                for (string? rest = each; rest is not null;)
                {
                    if (rest.Length < each.Length)  // what followed a piece wider than the line
                    {
                        lines.Add(line);
                        line = "";
                    }
                    var word = rest;
                    rest = LineBreaks.Flow(lines, ref line, ref word, width, t => Measure(ui, t, style, size).W);  // Japanese and Chinese
                    var next = line.Length == 0 ? word : line + " " + word;
                    // (a pixel of slack: the browser that drew the plates fits a line its own width)
                    if (Measure(ui, next, style, size).W <= width + MathF.Max(1, U(1.5f)) || width <= 0)
                    {
                        line = next;
                        continue;
                    }
                    if (line.Length > 0) lines.Add(line);
                    line = word;
                    while (line.Length > 1 && Measure(ui, line, style, size).W > width)
                    {
                        var cut = FitCount(ui, line, style, size, width);
                        lines.Add(line[..cut]);
                        line = line[cut..];
                    }
                }
            }
            lines.Add(line);
        }
        var result = lines.ToArray();
        _wraps[key] = result;
        return result;
    }

    // How many characters of `s` fit in `width` (at least one; never half a surrogate pair).
    private static int FitCount(UiDraw ui, string s, GameTextStyle style, float size, float width)
    {
        int lo = 1, hi = s.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (ui.MeasureStyledText(s[..mid], style, size).Width <= width) lo = mid;
            else hi = mid - 1;
        }
        if (lo < s.Length && lo > 1 && char.IsHighSurrogate(s[lo - 1])) lo--;
        return Math.Max(1, lo);
    }

    // `text` on one line in `width` pixels, ending with "..." when it does not fit.
    private string Fit(UiDraw ui, string text, GameTextStyle style, float size, float width)
    {
        if (width <= 0 || Measure(ui, text, style, size).W <= width) return text;
        var n = FitCount(ui, text + "...", style, size, width) - 3;
        return n <= 0 ? "..." : string.Concat(text.AsSpan(0, n).TrimEnd(), "...");
    }

    // Wrapped text at (x, y) in `width`; returns its height.
    private float Paragraph(UiDraw ui, float x, float y, float width, string text, GameTextStyle style, float size, UiToken ink)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var lh = LineHeight(ui, style, size);
        var lines = Wrap(ui, text, style, size, width);
        for (var i = 0; i < lines.Length; i++) Text(ui, x, y + i * lh, lines[i], style, size, ink);
        return lines.Length * lh;
    }

    // ---- the facts the library asks for ----

    /// <summary>The live answers: restart-pending settings (the registered configs, read once a second), the manifests'
    /// authors and descriptions (<see cref="About"/>), kiln-sfi's do-not-save warnings.</summary>
    private sealed class LiveFacts(PageMods page) : IModsFacts
    {
        private HashSet<string> _restart = [];
        private ulong _restartFrame;
        private long _restartStamp, _aboutStamp = -1;
        private object? _sfiView;
        private long _sfiStamp;

        public ulong Frame { get; private set; }

        public long Stamp { get; private set; }

        public void Invalidate() => _restartFrame = 0;

        public void Refresh(ulong frame)
        {
            Frame = frame;
            var changed = false;
            if (_restartFrame == 0 || frame - _restartFrame >= 60 || frame < _restartFrame)
            {
                _restartFrame = Math.Max(1, frame);
                HashSet<string> now;
                try { now = page.RestartSource(); }
                catch (Exception) { now = []; }
                if (!now.SetEquals(_restart))
                {
                    _restart = now;
                    _restartStamp++;
                    changed = true;
                }
            }
            var about = page.AboutCache.Stamp;
            if (about != _aboutStamp)
            {
                _aboutStamp = about;
                changed = true;
            }
            var view = SfiSafetyNotice.Model.View;
            if (!ReferenceEquals(view, _sfiView))
            {
                _sfiView = view;
                _sfiStamp++;
                changed = true;
            }
            if (changed) Stamp++;
        }

        public bool NeedsRestart(CatalogMod m)
        {
            foreach (var part in m.Parts())
                if (part.Engine == "kiln" && _restart.Contains(part.Id)) return true;
            return false;
        }

        public ModAbout? About(CatalogMod m) => page.AboutCache.Get(m);

        public ModAboutFailure? AboutFailure(CatalogMod m) => page.AboutCache.Failure(m);

        public SfiWarning? DoNotSave(CatalogMod m) => SfiSafetyNotice.Badge(m);
    }

    // ShroudForge's switch, as the primary action changes it (the same edit its own on/off box makes).
    private static void Switch(string folder, bool on) => ShroudForgeUi.Edit(folder, null, JsonValue.Create(on));
}
