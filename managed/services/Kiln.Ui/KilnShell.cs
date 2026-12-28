// SPDX-License-Identifier: MIT
// The Kiln shell: the full-screen Kiln menu of the redesign (0.2.0-dev.32.2; DESIGN.md "Reading the screen", "Canvas and
// backdrop", "Motion and sound", "Controller and feedback"; plates 01, 07, 08, 12; the mock's style.css is the pixel
// reference). One model for every way in: the Insert key and the pause menu's MODS entry (kiln.ui's own menu, the stand-alone
// overlay), the main menu's MODS entry (the game page, GamePage.cs), Ui.MenuOpen and KilnShell.Request from code.
//
// What it draws, in UI units at UiGameLook.Scale (the game's pixels per unit times the player's Kiln size):
//  - the header (112, full width): Kiln's mark and KILN, a gold thread with diamonds, the connection on the right;
//  - the section rail (254 wide, 30 before the work area): Game menu / Mods, Settings, Keys, HUD (in a world only:
//    PageHud.Listed), Server, Commands (in a world only: PageCommands.Listed), Conflicts; Mods / the
//    sections mods added (Ui.AddMenuSection, UiMenuSections.cs; the caption only with one); Developer / Tools; the active
//    profile at its foot;
//  - the page's work area (IKilnPage; today's page for a section no page lane has replaced yet, ShellLegacyPages.cs);
//  - the hint bar (84, full width): Kiln's ember mark and line, the hints of the device used last, right to left.
// The bounded work area: 72-unit outer insets, centred at most 1992 units wide (ultrawide: the world shows at the sides).
// Open 220 ms rising 6 units, close 150 ms easing in, the page settling 6 units sideways on a section change, all from the
// tokens (immediate with reduced motion); the game's sounds for open, close, section change, back, hover and focus.
// Back (B / Esc / the Back hint) closes one open thing per press: the modal, the page's own layer, the page's route, else
// the menu. Where the focus is (the rail, a page's list, its detail, a search box) is never a level: with nothing open the
// first press closes, wherever the focus is (ShellNav.Back, GitHub kiln#182). The shell claims Back from kiln.ui every frame
// it is open (UiNative.ClaimBack, a 500 ms lease); on an older kiln-ui.dll without the claim kiln.ui closes the menu on
// Escape and the shell opens it again when the press only unwound.
// The world behind: kiln.screen's backdrop (lane backdrop, requested by UiEngine while the shell shows); where it does not draw
// (the player's "Off", no kiln.screen) the shell dims the world itself (FlatDim).
// Render thread, apart from Request and Key (any thread / the window thread).
using System.Diagnostics;


namespace Kiln;

/// <summary>The shell's rectangles in screen pixels for a display and a scale (DESIGN.md "Canvas and backdrop").</summary>
/// <param name="Scale">Pixels per UI unit.</param>
/// <param name="Inset">The outer inset in pixels: 72 units, or more on a display wider than the bounded work area.</param>
/// <param name="Header">The header bar, full width.</param>
/// <param name="Footer">The hint bar, full width.</param>
/// <param name="Rail">The section rail.</param>
/// <param name="Content">The page's work area, right of the rail.</param>
internal readonly record struct ShellLayout(float Scale, float Inset, PageRect Header, PageRect Footer, PageRect Rail, PageRect Content)
{
    /// <summary>The work area's gap under the header and over the hint bar, in units (style.css .workspace margins).</summary>
    internal const float TopGap = 42, BottomGap = 38;

    /// <summary>The smallest canvas the shell lays out on, in units: a larger player size gives way to it.</summary>
    internal const float MinCanvasWidth = 1280, MinCanvasHeight = 720;

    /// <summary>The scale to use on a display: <paramref name="scale"/>, made smaller when the canvas would be narrower or
    /// shorter than the shell's minimum (a large Kiln size on a small display).</summary>
    public static float Fit(float width, float height, float scale)
    {
        var s = scale > 0 ? scale : Math.Min(width / 1920f, height / 1080f);
        if (width > 0) s = Math.Min(s, width / MinCanvasWidth);
        if (height > 0) s = Math.Min(s, height / MinCanvasHeight);
        return s > 0 ? s : 1;
    }

    /// <summary>The layout of a <paramref name="width"/> x <paramref name="height"/> pixel display at <paramref name="scale"/>
    /// pixels per unit, with the tokens' sizes.</summary>
    public static ShellLayout Compute(float width, float height, float scale, UiTokens t)
    {
        var s = Fit(width, height, scale);
        float w = width / s, h = height / s;  // the canvas in units
        var inset = Math.Max(t.Metric(UiMetric.OuterInset), (w - t.Metric(UiMetric.WorkMaxWidth)) / 2);
        float headerH = t.Metric(UiMetric.HeaderHeight), footerH = t.Metric(UiMetric.FooterHeight);
        float railW = t.Metric(UiMetric.SidebarWidth), gap = t.Metric(UiMetric.RailGap);
        var y0 = headerH + TopGap;
        var y1 = Math.Max(y0, h - footerH - BottomGap);
        var cx = inset + railW + gap;
        var cw = Math.Max(0, w - inset - cx);
        return new ShellLayout(s, inset * s, new PageRect(0, 0, width, headerH * s), new PageRect(0, height - footerH * s, width, footerH * s),
            new PageRect(inset * s, y0 * s, railW * s, (y1 - y0) * s), new PageRect(cx * s, y0 * s, cw * s, (y1 - y0) * s));
    }

    /// <summary>The rail's parts top to bottom, in units (KilnShell.Rail; style.css .nav): the caption block over the rows, a
    /// row, the Developer caption's block before Tools (the Mods caption's before the mods' sections is the same), the active
    /// profile's block at the foot.</summary>
    internal const float RailTop = 80, RailRow = 66, RailDeveloper = 84, RailProfile = 90;

    /// <summary>The smallest factor on the rows' heights while the rail lists mods' sections: below it the rail scrolls
    /// (<see cref="RailScrolls"/>) instead of squeezing its rows further.</summary>
    internal const float RailMinFit = 0.75f;

    /// <summary>The rail's height in units for <paramref name="rows"/> rows, with the Developer caption's block and the Mods
    /// caption's block (<paramref name="mods"/>: one or more mods' sections listed).</summary>
    public static float RailNeed(int rows, bool developer, bool mods = false) =>
        RailTop + Math.Max(0, rows) * RailRow + (developer ? RailDeveloper : 0) + (mods ? RailDeveloper : 0);

    /// <summary>How the rail's <paramref name="rows"/> fit a rail <paramref name="height"/> units tall: the factor on their
    /// heights (1; less on a canvas shorter than about 926 units, a large Kiln size, so the last row never runs into the
    /// hint bar) and whether the active profile has room at its foot (else it is left out, never drawn over the rows). With
    /// mods' sections (<paramref name="mods"/>) the factor stays at <see cref="RailMinFit"/> or more and the rail scrolls
    /// when that does not fit (<see cref="RailScrolls"/>); without, the rail is as it was before mods could add sections.</summary>
    public static (float Rows, bool Profile) RailFit(float height, int rows, bool developer, bool mods = false)
    {
        var need = RailNeed(rows, developer, mods);
        if (!(height > 0)) return (0, false);
        var fit = Math.Min(1, height / need);
        return (mods ? Math.Max(RailMinFit, fit) : fit, height >= need + RailProfile);
    }

    /// <summary>The rail's rows do not fit even at <see cref="RailMinFit"/>: it scrolls (mods' sections listed only).</summary>
    public static bool RailScrolls(float height, int rows, bool developer, bool mods) =>
        mods && height > 0 && height < RailNeed(rows, developer, mods) * RailMinFit;
}

/// <summary>Who gets this frame's keys in the shell, without drawing (KilnShell's Body and Input; tests use it).</summary>
internal static class ShellKeys
{
    /// <summary>The letters a page may read this frame (<see cref="ShellPageContext.Letter"/>): none while the shell's modal
    /// is up (a confirmation traps the input: S behind it must not open a mod's settings).</summary>
    public static int ForPage(int letters, bool modal) => modal ? 0 : letters;

    /// <summary>The sections to step this frame: Q / E queued by the window thread, LB / RB, the Sections hint. None while the
    /// modal is up or the page holds the keys this frame (a text field, a capture, the pad's letter board).</summary>
    public static int Steps(int queued, bool lb, bool rb, bool hintClicked, bool modal, bool pageHolds) =>
        modal || pageHolds ? 0 : queued + (rb ? 1 : 0) - (lb ? 1 : 0) + (hintClicked ? 1 : 0);

    /// <summary>Back this frame: the Back hint was clicked, or Escape / B went down while the shell holds kiln.ui's Back claim
    /// (<paramref name="claimed"/>; without it kiln.ui has them) and nothing else had that press: not a page that held the
    /// keys last frame (<paramref name="pageHeld"/>: the text field Escape left, the capture Escape or B cancelled on the window
    /// thread; kiln.ui puts every Escape into ImGui's keys) or holds them now (<paramref name="pageHolds"/>), and not the game's
    /// error popup over its main-menu page last frame (<paramref name="gameDialogWas"/>: the press closed it).</summary>
    public static bool Back(bool hintClicked, bool claimed, bool pageHeld, bool pageHolds, bool gameDialogWas, bool escape, bool padB,
        bool mouseBack = false) =>
        hintClicked || (claimed && !pageHeld && !pageHolds && !gameDialogWas && (escape || padB || mouseBack));

    /// <summary>The frame's Back and section steps (KilnShell.Input, after the page and the confirmation drew): the page holds
    /// the keys (<see cref="ShellPageContext.HoldKeys"/>), or a game-look widget of the page or the confirmation had this
    /// press (<see cref="UiWidgets.HeldBack"/>: a drop-down open, a field or a slider's number being typed in, which Esc / B
    /// closed or cancelled), so one press has one effect and the next press is the shell's.</summary>
    public static (bool Back, int Steps) Press(ulong frame, bool pageHolds, bool pageHeld, bool modal, bool claimed, bool gameDialogWas,
        bool escape, bool padB, bool backClicked, int queued, bool lb, bool rb, bool stepClicked, bool mouseBack = false)
    {
        var holds = pageHolds || UiWidgets.HeldBack(frame);
        return (Back(backClicked, claimed, pageHeld, holds, gameDialogWas, escape, padB, mouseBack),
            Steps(queued, lb, rb, stepClicked, modal, holds));
    }

    /// <summary>Mouse4 (Back) and Mouse5 (Forward) history navigation this frame (KilnShell.Input): suppressed while the page
    /// held keys last frame or holds them now (text field, key capture, letter board), a game-look widget had this press
    /// (drop-down, text edit, drag), or the game's error popup closed this frame. Mouse5 Forward is also suppressed while the
    /// shell's modal is up (Mouse4 dismisses the modal first). At most one direction fires per frame.</summary>
    public static (bool Back, bool Forward) MouseHistory(ulong frame, bool pageHolds, bool pageHeld, bool modal,
        bool gameDialogWas, bool mouseBack, bool mouseForward)
    {
        var holds = pageHolds || UiWidgets.HeldBack(frame);
        if (pageHeld || holds || gameDialogWas) return (false, false);
        if (mouseBack) return (true, false);
        return (false, !modal && mouseForward);
    }
}

/// <summary>The full-screen Kiln menu: header, section rail, hint bar, motion, sounds, backdrop, navigation.</summary>
internal static partial class KilnShell
{
    // ---- the pages (lanes C2-C5 implement these in their own files) ----
    static partial void ModsPage(ref IKilnPage? page);
    static partial void SettingsPage(ref IKilnPage? page);
    static partial void KeysPage(ref IKilnPage? page);
    static partial void ServerPage(ref IKilnPage? page);
    static partial void ConflictsPage(ref IKilnPage? page);
    static partial void ToolsPage(ref IKilnPage? page);
    static partial void CommandsPage(ref IKilnPage? page);  // PR #169's command browser (PageCommands.cs)
    static partial void HudPage(ref IKilnPage? page);  // the player's HUD editor (PageHud.cs)
    // lane C5: the confirmation drawn inside the shell (PLAN.md 5.2)
    static partial void ShellModal(ref IShellModal? modal);

    // ---- integration seams ----
    // Lane backdrop's UiBackdrop.FlatDim: true when kiln.screen draws no backdrop this frame and the shell dims the world itself
    // (KilnShell.Backdrop.cs).
    static partial void BackdropFlat(ref bool flat);
    // The world's name for the header (the Server page's, PageServer.cs), or null.
    static partial void WorldName(ref string? name);
    // Ui.Confirm's game dialog (UiConfirm.cs with lane C5's routing patch; PLAN.md 5.2: the shell does not open over it):
    // hold = true while a question shows or waits there; the shell stays closed, the input goes back to the game, and kiln.ui's
    // menu opens again right after the answer (the open is not dropped).
    static partial void GameDialogHolds(MenuHost host, ref bool hold);

    /// <summary>The game's confirmation dialog keeps the shell from opening this frame (<see cref="GameDialogHolds"/>).</summary>
    internal static bool HeldByGameDialog(MenuHost host)
    {
        var hold = false;
        GameDialogHolds(host, ref hold);
        return hold;
    }

    /// <summary>The navigation model (sections, routes, focus memory, back order).</summary>
    internal static readonly ShellNav Nav = new();

    private static readonly ShellMotion Motion = new();
    private static readonly ShellDeviceTracker Devices = new();
    private static readonly ShellPageContext Ctx = new(Nav);
    private static readonly ShellHintList PageHints = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private static IKilnPage?[]? _pages;
    private static readonly bool[] Faulted = new bool[ShellNav.Count];  // Kiln's own pages (a mod's section goes when it throws)
    // the mods' sections per slot (index: slot - ShellNav.Count) as the rail has them (SyncMenuSections): their numbers
    // (MenuSections.Entry.Seq, 0 none), never their pages, so a removed section's code is not held between frames (kiln.ui
    // draws none while nothing asks: an unloaded mod's load context could not be collected); replaced whole, any thread reads it
    private static long[] _modSlots = new long[ShellNav.ModSlots];
    private static long _sectionsVersion = -1;
    private static IShellModal? _modal;
    private static bool _modalAsked;

    // a mod's section (Ui.OpenMenuSection) is named by its mod and id, found on the render thread when the request is taken
    private sealed record Want(ShellSection Section, string? Target, string? ModId = null, string? SectionId = null);
    private static Want? _request;          // any thread -> render thread
    private static Want? _applyingRequest;  // the request TakeRequests is applying right now (read by ServerWindowChoice)
    private static int _steps;              // Q / E from the window thread
    private static int _letters;            // A-Z pressed (bit per letter) for the pages, from the window thread
    private static volatile bool _holdKeys; // the page held the keys last frame (a text field, a capture)
    private static volatile bool _open;     // the model is open (the window thread's view)

    private static bool _padBack, _heldKeysBefore;  // this frame's B press; the page held the keys last frame (a text field)
    private static bool _unclaimedBackHandled;      // this frame's unclaimed fallback path already handled Escape / B / Mouse4
    private static bool _started, _claimed, _closeAsked, _appearing, _navVisible, _visibleWas;
    private static volatile bool _disabled;
    // the shell asked the game to leave its main-menu page; frames since (the page shows until the game's next UI frame)
    private static bool _leaving;
    private static int _leavingFrames;
    private const int LeaveFrames = 60;
    // the game's error popup over its main-menu page this frame; it was there last frame (this frame's Escape / B closed it)
    private static bool _gameDialog, _backMuted;
    private static bool _modalSaid;  // a throwing confirmation was logged
    private static MenuHost _lastHost = MenuHost.Standalone;
    private static uint _padHeld;
    private static (float X, float Y)? _pointerWas;
    private static int _railHover = -1, _railFocus = -1;
    private static UiTokens _t = UiGameLook.Tokens;
    private static float _alpha = 1;

    /// <summary>The shell draws now (opening, open or closing).</summary>
    internal static bool Visible => Motion.Visible;

    /// <summary>Frames the shell needs drawn (kiln.ui's demand): 1 while visible, so the closing motion and a re-open after a
    /// native close still get frames; 0 once it turned itself off.</summary>
    internal static uint Demand => !_disabled && (Motion.Visible || _open) ? 1u : 0u;

    /// <summary>The shell faulted and turned itself off for this session (<see cref="TurnOff"/>). Any thread.</summary>
    internal static bool Disabled => _disabled;

    /// <summary>The shell can draw here: kiln.ui with the layout calls and kiln.ui.theme (else UiEngine keeps the old hosts:
    /// an older kiln.ui, or the shell turned itself off after a fault).</summary>
    internal static bool Usable(UiDraw ui) => !_disabled && ui.HasLayout && UiGameLook.Available;

    /// <summary>The shell is open on a section other than <paramref name="s"/> (any thread: ShroudForge's F9 shows ShroudForge
    /// then instead of closing).</summary>
    internal static bool OpenElsewhere(ShellSection s) => _open && Nav.Section != s;

    /// <summary>This frame's tokens (today's pages inside the shell read them; one read a frame).</summary>
    internal static UiTokens TokensNow => _t;

    /// <summary>Opens the Kiln menu on <paramref name="section"/>, with <paramref name="target"/> for its page
    /// (<see cref="IKilnPage.Open"/>). Any thread.</summary>
    internal static void Request(ShellSection section, string? target = null)
    {
        Volatile.Write(ref _request, new Want(section, target));
        if (!Ui.MenuOpen) Ui.MenuOpen = true;
    }

    /// <summary>Opens the Kiln menu on <paramref name="modId"/>'s section <paramref name="sectionId"/> (null: its first on the
    /// rail), with <paramref name="target"/> for its page (Ui.OpenMenuSection). The section is found when the render thread
    /// takes the request: one added just before is on the rail by then, one removed meanwhile (its slot perhaps another
    /// mod's now) opens nothing. Any thread.</summary>
    internal static void RequestModSection(string modId, string? sectionId, string? target)
    {
        Volatile.Write(ref _request, new Want(ShellSection.Mods, target, modId, sectionId));
        if (!Ui.MenuOpen) Ui.MenuOpen = true;
    }

    // The section a request names, on the rail now (the mods' sections synced first), or null (a mod's section that went).
    private static ShellSection? Resolve(Want w)
    {
        if (w.ModId is null) return w.Section;
        SyncMenuSections();
        return MenuSections.Find(w.ModId, w.SectionId) is { } s && Nav.IsListed(s) ? s : null;
    }

    /// <summary>The server window key currently chosen on the Server page, or pending in an unapplied Server page request.
    /// Any thread.</summary>
    internal static string? ServerWindowChoice()
    {
        if (ServerWindowTarget(Volatile.Read(ref _request)) is { } queued) return queued;
        if (ServerWindowTarget(Volatile.Read(ref _applyingRequest)) is { } applying) return applying;
        if (Volatile.Read(ref _pages) is { } pages && pages[(int)ShellSection.Server] is PageServer server)
            return server.Choice;
        return null;
    }

    private static string? ServerWindowTarget(Want? w) =>
        w is { Section: ShellSection.Server, ModId: null, Target: { } target }
        && target.StartsWith("window:", StringComparison.Ordinal)
            ? target["window:".Length..]
            : null;

    /// <summary>The page lanes' pages, made once; null for a section none implements yet. Any thread (ShroudForge's key asks
    /// PageMods.Shows from its own): the first caller makes them under a lock, every later read is the published array. A
    /// mod's slot: the page of the section the rail has there, while it is still added.</summary>
    internal static IKilnPage? Provided(ShellSection s) =>
        ShellNav.IsMod(s) ? MenuSections.PageOf(Volatile.Read(ref _modSlots)[(int)s - ShellNav.Count]) :
        (int)s is >= 0 and < ShellNav.Count ? (Volatile.Read(ref _pages) ?? MakePages())[(int)s] : null;

    private static readonly Lock PagesLock = new();

    private static IKilnPage?[] MakePages()
    {
        lock (PagesLock)
        {
            if (_pages is { } made) return made;
            IKilnPage? mods = null, settings = null, keys = null, server = null, conflicts = null, tools = null, commands = null, hud = null;
            ModsPage(ref mods);
            SettingsPage(ref settings);
            KeysPage(ref keys);
            ServerPage(ref server);
            ConflictsPage(ref conflicts);
            ToolsPage(ref tools);
            CommandsPage(ref commands);
            HudPage(ref hud);
            IKilnPage?[] pages = [mods, settings, keys, server, conflicts, tools, commands, hud];
            Volatile.Write(ref _pages, pages);
            return pages;
        }
    }

    /// <summary>The page that draws a section: the page lane's, or today's (until it lands or after it faulted).</summary>
    internal static IKilnPage PageFor(ShellSection s)
    {
        // a mod's section: its page; a slot whose section went during this frame (until the next frame shows Mods): nothing
        if (ShellNav.IsMod(s)) return Provided(s) ?? VacatedMenuPage.Instance;
        if ((int)s is < 0 or >= ShellNav.Count) return ShellLegacyPages.For(ShellSection.Mods);
        return !Faulted[(int)s] && Provided(s) is { } p ? p : ShellLegacyPages.For(s);
    }

    /// <summary>Hands the mods' sections (Ui.AddMenuSection) to the rail when they changed: which section holds each slot, their
    /// order (ShellNav.SetModSections), a slot that holds another section than before forgets its routes and focus, and the
    /// shell shows Mods when the section shown went. The page that went is told Hidden when Mods takes its place (Showing).
    /// Render thread, at each frame's start and before a request names a mod's section (tests call it).</summary>
    internal static void SyncMenuSections()
    {
        var (version, entries) = MenuSections.Snapshot();
        if (version == _sectionsVersion) return;
        _sectionsVersion = version;
        var slots = new long[ShellNav.ModSlots];
        var order = new List<ShellSection>(entries.Length);
        foreach (var e in entries)
        {
            slots[(int)e.Slot - ShellNav.Count] = e.Seq;
            order.Add(e.Slot);
        }
        var old = Volatile.Read(ref _modSlots);
        var reset = new List<ShellSection>();
        for (var i = 0; i < slots.Length; i++)
            if (old[i] != slots[i])
            {
                var slot = (ShellSection)(ShellNav.Count + i);
                reset.Add(slot);
                BadgeTexts[(int)slot] = null;
            }
        Volatile.Write(ref _modSlots, slots);
        Nav.SetModSections(order, reset, slots);
    }

    /// <summary>Puts Commands (<see cref="PageCommands.Listed"/>; a server's commands mean nothing in the main menu, whose rail
    /// stays the six) and HUD (<see cref="PageHud.Listed"/>: there is no HUD to arrange outside a world) on the rail while the
    /// game is in a world and takes them off again; the shell shows Mods when the section shown goes. Render thread, at each
    /// frame's start (tests call it).</summary>
    internal static void SyncListed()
    {
        bool listed;
        try { listed = PageCommands.Listed(); }
        catch (Exception) { listed = false; }  // Kiln.Client not started (an early main menu)
        if (listed != Nav.IsListed(ShellSection.Commands)) Nav.SetListed(ShellSection.Commands, listed);
        try { listed = PageHud.Listed(); }
        catch (Exception) { listed = false; }
        if (listed != Nav.IsListed(ShellSection.Hud)) Nav.SetListed(ShellSection.Hud, listed);
    }

    /// <summary>The shell is open on <paramref name="s"/>. Closing motion draws it but must not request data. Render thread.</summary>
    internal static bool Shows(ShellSection s) => Nav.IsOpen && Nav.Section == s;

    /// <summary>The shell's modal layer (lane C5), or null.</summary>
    internal static IShellModal? Modal
    {
        get
        {
            if (!_modalAsked)
            {
                ShellModal(ref _modal);
                _modalAsked = true;
            }
            return _modal;
        }
    }

    // ---- the window thread ----

    /// <summary>Kiln.Ui's key hook (UiEngine.Key, outside text fields): Q / E step the sections, letters are noted for the
    /// pages. True: the press is the shell's. (Escape and the pad's B are read from ImGui each frame: Input.)</summary>
    internal static bool Key(uint vk, KeyMods mods, bool down, bool repeat, bool pad)
    {
        if (!_open || !down || pad || repeat || mods != KeyMods.None || _holdKeys) return false;
        if (vk is < 0x41 or > 0x5A) return false;
        Interlocked.Or(ref _letters, 1 << (int)(vk - 0x41));
        if (vk == 0x51) { Interlocked.Decrement(ref _steps); return true; }  // Q
        if (vk == 0x45) { Interlocked.Increment(ref _steps); return true; }  // E
        return false;
    }

    /// <summary>Tests: the window thread's view of an open shell and of the page holding the keys; with
    /// <paramref name="section"/>, the model open there.</summary>
    internal static void SetForTests(bool open, bool holdKeys = false, ShellSection? section = null)
    {
        _open = open;
        _holdKeys = holdKeys;
        if (section is { } s) Nav.Open(s);
        else if (!open) Nav.Close();
        Interlocked.Exchange(ref _steps, 0);
        Interlocked.Exchange(ref _letters, 0);
    }

    /// <summary>Clears in-memory session navigation state (history, reopen target, per-section routes/focus and
    /// Settings scroll/selection state) on profile change or restart.</summary>
    internal static void ResetSession()
    {
        Nav.ResetSession();
        if (Provided(ShellSection.Settings) is PageSettings settings) settings.ResetSession();
        if (Provided(ShellSection.Server) is PageServer server) server.ResetSession();
    }

    private static void CheckProfile()
    {
        string? dir;
        try { dir = KilnPaths.Config; }
        catch (Exception) { return; }
        if (!Nav.CheckProfile(dir)) return;
        if (Provided(ShellSection.Settings) is PageSettings settings) settings.ResetSession();
        if (Provided(ShellSection.Server) is PageServer server) server.ResetSession();
    }

    private static bool IsLocationValid(ShellLocation loc)
    {
        if (!Nav.IsListed(loc.Section)) return false;
        if (ShellNav.IsMod(loc.Section) && Provided(loc.Section) is not ModMenuPage) return false;
        var page = PageFor(loc.Section);
        try { return page.IsValidLocation(loc.Route, loc.Detail); }
        catch (Exception) { return false; }
    }

    private static void RestoreDetailFor(ShellLocation loc)
    {
        if (loc.Detail is null) return;
        var page = PageFor(loc.Section);
        try { page.RestoreDetail(loc.Detail, Ctx); }
        catch (Exception e) { PageFault(loc.Section, page, "RestoreDetail", e); }
    }

    /// <summary>Tests: the shell closed, on and back on Mods, every section at its root (an earlier test's routes do not
    /// leak into the next one's <c>Nav.Go</c>).</summary>
    internal static void ResetForTests()
    {
        Nav.ForgetRoutesForTests();
        if (Provided(ShellSection.Settings) is PageSettings settings) settings.ResetSession();
        // Until a frame actually draws the widget page, F9 belongs to the legacy page.
        if (Provided(ShellSection.Mods) is PageMods mods) mods.DrewForTests(false);
        if (Provided(ShellSection.Server) is PageServer server) server.ResetChoiceForTests();
        _disabled = _leaving = _gameDialog = _backMuted = false;
        _unclaimedBackHandled = false;
        _shown = null;
        MenuSections.ResetForTests();
        SyncMenuSections();
        Nav.SetListed(ShellSection.Commands, false);  // the main menu's rail
        Nav.SetListed(ShellSection.Hud, false);
        SetForTests(open: false);
        Volatile.Write(ref _request, null);
        Volatile.Write(ref _applyingRequest, null);
        Nav.ForgetRoutesForTests();
        Motion.Stop();
    }

    /// <summary>Tests: the request from code waiting for the render thread (<see cref="Request"/>), or null; a mod's section
    /// as the slot its mod and id name now (null: none).</summary>
    internal static (ShellSection? Section, string? Target)? PendingForTests => Volatile.Read(ref _request) is { } w
        ? (w.ModId is null ? w.Section : MenuSections.Find(w.ModId, w.SectionId), w.Target)
        : null;

    /// <summary>Tests: the render thread's handling of a request from code, without drawing (it syncs the mods' sections itself
    /// when the request names one).</summary>
    internal static void TakeRequestsForTests() => TakeRequests(Clock.Elapsed.TotalMilliseconds);

    /// <summary>Tests: what the window thread queued (section steps, letters) since the last call.</summary>
    internal static (int Steps, int Letters) TakeQueuedForTests() =>
        (Interlocked.Exchange(ref _steps, 0), Interlocked.Exchange(ref _letters, 0));

    // ---- the render thread ----

    /// <summary>The Kiln menu this frame: <paramref name="host"/> is MenuHosts.Choose's answer (None: closed).</summary>
    internal static void Frame(UiDraw ui, MenuHost host, in MenuPageView page)
    {
        try
        {
            FrameCore(ui, host, page);
        }
        catch (Exception e)
        {
            TurnOff(e);
        }
    }

    /// <summary>The shell failed: off for this session, so the old hosts draw the menu from the next frame (UiEngine asks
    /// <see cref="Usable"/>), with the menu still open as it was. Nothing of the shell's stays: no frames asked (Demand), no
    /// keys taken (Key), the model closed (the confirmation goes back to its own host); its Back claim lapses by itself
    /// (500 ms). Logged once: the shell is never asked again.</summary>
    internal static void TurnOff(Exception e)
    {
        _disabled = true;
        Showing(null);
        _open = false;
        _holdKeys = false;
        _leaving = false;
        Volatile.Write(ref _request, null);
        Nav.Close();
        Motion.Stop();
        Interlocked.Exchange(ref _steps, 0);
        Interlocked.Exchange(ref _letters, 0);
        UiEngine.Log(LogLevel.Error, "the Kiln menu's shell failed and is off for this session (the previous menu takes over): " + e);
        UiEngine.Recount();
    }

    private static void FrameCore(UiDraw ui, MenuHost host, in MenuPageView page)
    {
        _unclaimedBackHandled = false;
        try
        {
            FrameCoreBody(ui, host, page);
        }
        finally
        {
            _unclaimedBackHandled = false;
        }
    }

    private static void FrameCoreBody(UiDraw ui, MenuHost host, in MenuPageView page)
    {
        var now = Clock.Elapsed.TotalMilliseconds;
        _t = UiGameLook.Tokens;
        CheckProfile();
        SyncMenuSections();  // the mods' sections on the rail, before an open or a request names one
        SyncListed();  // Commands and HUD: on the rail in a world
        if (!_started)
        {
            _started = true;
            UiGameLook.Preload();  // the game's art and sounds read now (the main menu), not at the first open
        }
        var input = UiWidgets.Input;
        if (host != MenuHost.GamePage) GamePageHost.NotShown();
        // after the shell asked the game to leave its main-menu page, the page shows until the game's next UI frame: that is
        // no reason to open the shell again (a give-up after LeaveFrames, should the game not leave)
        if (_leaving && (host != MenuHost.GamePage || ++_leavingFrames > LeaveFrames)) _leaving = false;
        var nativeOpen = host != MenuHost.None;
        if (nativeOpen) _lastHost = host;
        var padBack = _padBack = PadBackPressed(ui, input);
        _heldKeysBefore = _holdKeys;
        // the game's error popup over its page last frame: this frame's Escape / B closed it (the game had them), not Back
        _backMuted = _gameDialog;
        _gameDialog = host == MenuHost.GamePage && page.ErrorPopup;
        if (nativeOpen && !Nav.IsOpen)
        {
            if (_leaving) GamePageHost.ShellFrame(page, out _);  // the page's watchdog: a host is here while it leaves
            else if (!HeldByGameDialog(host)) OpenNow(now, host);
        }
        else if (!nativeOpen && Nav.IsOpen)
        {
            // kiln.ui closed the menu: its key, code, the game page left; or, on a kiln-ui.dll without the Back claim (or
            // after a hitch longer than its lease), Escape / B (or Mouse4 on an older 32.34-33.6 kiln-ui.dll).
            if (!_closeAsked && _lastHost == MenuHost.Standalone)
            {
                if (ui.MouseBackPressed())
                {
                    // An older 32.34-33.6 kiln-ui.dll closed the menu on Mouse4 when unclaimed (or after a lease lapse).
                    // Mouse4 never closes the Kiln menu at history root: handle history Back once and keep the menu open.
                    _unclaimedBackHandled = true;
                    if (!UiWidgets.HeldBack(ui.FrameNumber) && !_heldKeysBefore && !_backMuted) DoMouseBack(now);
                    Ui.MenuOpen = true;
                    host = MenuHost.Standalone;
                }
                else if (!_claimed && (ui.KeyPressed(UiKey.Escape) || padBack))
                {
                    _unclaimedBackHandled = true;
                    if (UiWidgets.HeldBack(ui.FrameNumber) || _heldKeysBefore || _backMuted || ShellNav.Unwound(DoBack(now)))
                    {
                        Ui.MenuOpen = true;
                        host = MenuHost.Standalone;
                    }
                    else CloseCore(now, asked: false, fromBack: true);
                }
                else CloseNow(now, asked: false);
            }
            else CloseNow(now, asked: false);
        }
        // Back is the shell's while it is open (the lease lapses 500 ms after the last claim)
        _claimed = Nav.IsOpen && UiNative.ClaimBack();
        if (Nav.IsOpen) TakeRequests(now);
        var visible = Motion.Visible;
        if (visible != _visibleWas)
        {
            _visibleWas = visible;
            UiEngine.Recount();
        }
        var (alpha, drop) = Motion.Pose(now, _t);
        if (!Motion.Visible)
        {
            _closeAsked = false;
            return;
        }
        if (host == MenuHost.GamePage && !GamePageHost.ShellFrame(page, out var first))
        {
            if (first) _appearing = true;
            return;  // the game's error popup is on top: the player uses it
        }
        Observe(ui, input, padBack);
        Draw(ui, now, alpha, drop);
    }

    private static void OpenNow(double now, MenuHost host)
    {
        CheckProfile();
        Array.Clear(Faulted);  // try each page again on a new menu visit; another throw falls back and logs once again
        var want = Volatile.Read(ref _request);
        var hasPendingMods = want is null && ModManagerHost.Page.PendingRequest is not null;
        var explicitSection = want is not null ? Resolve(want) : hasPendingMods ? ShellSection.Mods : (ShellSection?)null;
        var hasTarget = (explicitSection is not null && want?.Target is not null) || hasPendingMods;
        Nav.Open(explicitSection, IsLocationValid, recordHistory: !hasTarget);
        if (!hasTarget) RestoreDetailFor(Nav.CurrentLocation);
        Motion.Open(now, _t);
        _open = true;
        _closeAsked = _leaving = false;
        _holdKeys = _heldKeysBefore = false;  // what a page held when the shell last closed is gone
        _appearing = true;
        _railHover = _railFocus = _railRevealed = -1;
        if (host != MenuHost.GamePage) UiGameLook.PlaySound(UiSound.Open);  // the game plays its own for its page
        UiEngine.Recount();
    }

    /// <summary>Closes the shell: the model, the motion and the sound; <paramref name="asked"/>: the shell decided it (Back, a
    /// page), so kiln.ui's menu is closed (or the game page left) too.</summary>
    private static void CloseNow(double now, bool asked) => CloseCore(now, asked, fromBack: false);

    /// <summary>Closes the shell. <paramref name="fromBack"/>: closed via Esc / B / the Back hint rather than a direct close
    /// (menu key, code), so an unwound route can be restored on reopen.</summary>
    private static void CloseCore(double now, bool asked, bool fromBack)
    {
        _equipmentSheet = _equipmentClick = null;
        _equipmentGesture = default;
        Showing(null);
        Nav.Close(fromBack);
        Motion.Close(now, _t);
        _open = false;
        _holdKeys = false;
        Volatile.Write(ref _request, null);
        Interlocked.Exchange(ref _steps, 0);
        if (_lastHost != MenuHost.GamePage) UiGameLook.PlaySound(UiSound.Close);
        if (asked)
        {
            _closeAsked = true;
            if (_lastHost == MenuHost.GamePage)
            {
                GamePageHost.Leave();
                _leaving = true;
                _leavingFrames = 0;
            }
            else Ui.MenuOpen = false;
        }
        UiEngine.Recount();
    }

    // B / Esc / the Back hint: the modal, the page, the route, then close (the caller closes on Close).
    private static ShellBackStep DoBack(double now)
    {
        var modal = ActiveModal();
        var modalTook = false;
        if (modal is not null)
        {
            try { modalTook = modal.Back(); }
            catch (Exception e) { ModalFault(null, "Back", e); }  // never a Back that is stuck behind it
        }
        var section = Nav.Section;
        var page = PageFor(section);
        var pageTook = false;
        if (!modalTook)
        {
            try { pageTook = page.Back(Ctx); }
            catch (Exception e) { PageFault(section, page, "Back", e); }
        }
        var step = Nav.Back(modalTook, pageTook);
        if (ShellNav.Unwound(step)) UiGameLook.PlaySound(UiSound.Back);
        return step;
    }

    // Mouse4 (XBUTTON1): modal, page layer, then session history backward; at the start of history does nothing and leaves
    // the menu open (GitHub kiln#300).
    private static bool DoMouseBack(double now)
    {
        var modal = ActiveModal();
        if (modal is not null)
        {
            var modalTook = false;
            try { modalTook = modal.Back(); }
            catch (Exception e) { ModalFault(null, "Back", e); }
            if (modalTook)
            {
                UiGameLook.PlaySound(UiSound.Back);
                return true;
            }
        }
        var section = Nav.Section;
        var page = PageFor(section);
        var pageTook = false;
        try { pageTook = page.Back(Ctx); }
        catch (Exception e) { PageFault(section, page, "Back", e); }
        if (pageTook)
        {
            UiGameLook.PlaySound(UiSound.Back);
            return true;
        }
        var prevSection = Nav.Section;
        if (!Nav.HistoryBack(IsLocationValid)) return false;
        RestoreDetailFor(Nav.CurrentLocation);
        if (Nav.Section != prevSection) Motion.SectionChanged(now);
        UiGameLook.PlaySound(UiSound.Back);
        return true;
    }

    // Mouse5 (XBUTTON2): session history forward (blocked while modal/text/dropdown/capture holds input).
    private static bool DoMouseForward(double now)
    {
        var prevSection = Nav.Section;
        if (!Nav.HistoryForward(IsLocationValid)) return false;
        RestoreDetailFor(Nav.CurrentLocation);
        if (Nav.Section != prevSection) Motion.SectionChanged(now);
        UiGameLook.PlaySound(UiSound.Open);
        return true;
    }

    // The shell's modal when it shows something now (a modal whose state throws counts as none).
    private static IShellModal? ActiveModal()
    {
        var m = Modal;
        if (m is null) return null;
        try { return m.Active ? m : null; }
        catch (Exception e)
        {
            ModalFault(null, "Active", e);
            return null;
        }
    }

    // A confirmation that throws: logged once for the session, and the question it shows answered with its safe choice
    // (cancel), so none waits for an answer nobody can give.
    private static void ModalFault(IShellModal? cancel, string what, Exception e)
    {
        if (!_modalSaid)
        {
            _modalSaid = true;
            UiEngine.Log(LogLevel.Error, $"the Kiln menu's confirmation threw ({what}; said once): {e}");
        }
        if (cancel is null) return;
        try { cancel.Back(); }
        catch (Exception) { }  // said above
    }

    // A page lane's page that throws (in any member): today's page takes its section over until the menu opens again, at its
    // root (the routes were the faulted page's), logged once per open. Today's own pages do not throw here (ShellLegacyPage).
    // A mod's section whose page throws here (Kiln's code around the mod's: the mod's own throws are caught in ModMenuPage) goes
    // for the session, as when its Draw throws.
    private static void PageFault(ShellSection section, IKilnPage page, string what, Exception e)
    {
        if (page is ModMenuPage mod)
        {
            mod.KilnFault(what, e);
            return;
        }
        if (page is ShellLegacyPage || (int)section is < 0 or >= ShellNav.Count || Faulted[(int)section]) return;
        Faulted[(int)section] = true;
        if (Nav.Section == section) Nav.PopToRoot();
        UiEngine.Log(LogLevel.Error, $"the Kiln menu's {section} page threw ({what}) and is replaced by the previous one until the menu is opened again: {e}");
    }

    // A request from code (Request) or the old Mods request (ShroudForge's F9: ModManagerHost.Page.Request).
    private static void TakeRequests(double now)
    {
        while (Volatile.Read(ref _request) is { } w)
        {
            Volatile.Write(ref _applyingRequest, w);
            if (Interlocked.CompareExchange(ref _request, null, w) != w)
            {
                Volatile.Write(ref _applyingRequest, null);
                continue;
            }
            try
            {
                if (Resolve(w) is { } section) Navigate(section, w.Target, now);
                else UiEngine.Log(LogLevel.Debug, $"the Kiln menu section '{w.SectionId ?? "(first)"}' of {w.ModId} asked to open is gone");
            }
            finally
            {
                Volatile.Write(ref _applyingRequest, null);
            }
            return;
        }
        if (ModManagerHost.Page.PendingRequest is null) return;
        if (Provided(ShellSection.Mods) is not null && !Faulted[(int)ShellSection.Mods])
        {
            if (ModManagerHost.Page.TakeRequestTarget() is { } r)
                Navigate(ShellSection.Mods, "engine:" + r.Engine + (r.Mod is { } m ? ";mod:" + m : ""), now);
        }
        else Navigate(ShellSection.Mods, null, now);  // today's Mods page takes the request itself when it draws
    }

    private static void Navigate(ShellSection section, string? target, double now)
    {
        if (ShellNav.IsMod(section) && !Nav.IsListed(section)) return;  // a mod's section no longer on the rail: never its slot's next one
        using (Nav.BatchNavigation())
        {
            if (section != Nav.Section && Nav.Go(section, ShellEntry.Requested)) SectionChanged(now);
            if (target is null) return;
            var page = PageFor(section);
            var known = false;
            try { known = page.Open(target, Ctx); }
            catch (Exception e) { PageFault(section, page, "Open", e); }
            if (!known) UiEngine.Log(LogLevel.Debug, $"the {section} page does not know '{target}'");
        }
        Nav.EnsureHistoryCurrent();
    }

    private static void Go(ShellSection section, double now)
    {
        if (Nav.Go(section)) SectionChanged(now);
    }

    private static void SectionChanged(double now)
    {
        Motion.SectionChanged(now);
        UiGameLook.PlaySound(UiSound.Tab);
    }

    // The device used last (kiln.ui's input snapshot when it is live, else what this frame saw), the controller glyph family,
    // and whether keyboard / controller navigation shows (a mouse player's moves hide it).
    private static void Observe(UiDraw ui, in UiWidgetInput input, bool padBack)
    {
        var pad = padBack || _padHeld != 0;
        var keys = NavCue.NavKeys(ui) || Volatile.Read(ref _letters) != 0;
        var mouse = NavCue.PointerMoved(ui, input, ref _pointerWas);
        ShellDevice? reported = input.Live ? input.Device == UiInputDevice.Gamepad ? ShellDevice.Gamepad : ShellDevice.Keyboard : null;
        Devices.Observe(pad, keys || mouse, reported);
        _navVisible = NavCue.Next(_navVisible, pad, keys, mouse);  // the rule UiKit keeps for mods' windows too
    }

    /// <summary>The game's input art folder of a glyph family ("inputAssets.gamepadButtons.&lt;this&gt;.faceBottom").</summary>
    internal static string GlyphField(UiGlyphFamily f) => f switch
    {
        UiGlyphFamily.PlayStation => "playstation",
        UiGlyphFamily.Switch => "nintendoSwitch",
        _ => "xbox",
    };

    // The B button went down this frame, from one source only (two would see one press on different frames): ImGui's
    // GamepadB on a kiln.ui with the Back claim (it has that key), else kiln.ui.input's view of the game's poll. Also which
    // controller buttons are held now (the input snapshot's when live, else the poll's), for the device in use.
    private static bool PadBackPressed(UiDraw ui, in UiWidgetInput input)
    {
        bool imgui;
        unsafe { imgui = UiNative.ClaimBackSlot != null; }
        var held = NavCue.PadHeld(input);  // the same facts UiKit's navigation rule reads in a mod's window
        var polled = (held & (uint)PadButtons.B) != 0 && (_padHeld & (uint)PadButtons.B) == 0;
        _padHeld = held;
        return imgui ? ui.KeyPressed(UiKey.GamepadB) : polled;
    }

    // ---- drawing ----

    private static void Draw(UiDraw ui, double now, float alpha, float drop)
    {
        var interactive = Nav.IsOpen;
        var L = ShellLayout.Compute(ui.Width, ui.Height, UiGameLook.Scale.Scale, _t);
        var s = L.Scale;
        var dy = drop * s;
        _alpha = alpha;
        var flat = true;
        BackdropFlat(ref flat);
        ui.PushStyleRaw(UiStyle.Player);  // today's pages inside draw in the player's look, as they did
        try
        {
            if (flat) FlatDim(ui, alpha);
            ui.NextWindowPos(0, 0, 1);
            ui.NextWindowSize(ui.Width, ui.Height, 1);
            var appearing = _appearing;
            _appearing = false;
            if (appearing && interactive) ui.FocusNextWindow();  // keyboard and controller go to the shell when it appears
            using var pad = ui.PushVar(UiStyleVar.WindowPadding, 0, 0);
            using var border = ui.PushVar(UiStyleVar.WindowBorderSize, 0);
            // closing: no mouse, no keyboard / controller navigation nor focus (ImGuiFlags.NoInputs)
            var flags = ModManagerChrome.PageFlags(appearing) | (interactive ? 0u : ImGuiFlags.NoInputs);
            var began = ui.BeginWindowNoClose("Kiln###kiln.shell", flags);
            try
            {
                if (began) Body(ui, now, alpha, dy, L, interactive);
            }
            finally
            {
                ui.EndWindow();  // ImGui needs it whatever Begin answered, and after a throw too
            }
        }
        finally
        {
            ui.PopStyleRaw();
        }
    }

    private static void Body(UiDraw ui, double now, float alpha, float dy, in ShellLayout L, bool interactive)
    {
        var s = L.Scale;
        var section = Nav.Section;
        var page = PageFor(section);
        Drawing(page, interactive);  // the page shown last frame is not this one: it is told first
        // a confirmation up as the frame starts traps the keys: the page behind it reads no letters (and no section keys or
        // Back: Input), and is told so for the controller buttons it reads itself
        var trapped = ActiveModal() is not null;
        using (Fade(ui, alpha))
        {
            Header(ui, L, dy, interactive && !trapped && !_heldKeysBefore && alpha >= .999f &&
                _lastHost == MenuHost.Standalone && _request == null && !ui.ButtonHeld(UiMouseButton.Right));
            Rail(ui, L, dy, interactive, now);
        }
        // the page: its work area moved by the open / close rise and the section change's settle
        var (sa, sx) = Motion.SectionPose(now, _t);
        var c = L.Content;
        Ctx.Content = new PageRect(c.X + sx * s, c.Y + dy, c.Width, c.Height);
        Ctx.Scale = s;
        Ctx.Device = Devices.Device;
        Ctx.NavVisible = _navVisible;
        Ctx.NowMs = now;
        Ctx.BeginFrame(Nav.TakeEntry());
        Ctx.ModalUp = trapped;
        Ctx.SetLetters(ShellKeys.ForPage(Interlocked.Exchange(ref _letters, 0), trapped));
        using (Fade(ui, alpha * sa)) DrawPage(ui, page, section);
        Nav.EndFrame();
        page = PageFor(section);  // today's page, when the page lane's faulted while drawing
        // the confirmation over everything (lane C5), with its own hints
        var modal = ActiveModal();
        if (modal is not null)
        {
            try { modal.Draw(ui, Ctx); }
            catch (Exception e) { ModalFault(modal, "Draw", e); }
        }
        PageHints.Clear();
        if (modal is not null)
        {
            try { modal.Hints(PageHints); }
            catch (Exception e)
            {
                PageHints.Clear();
                ModalFault(null, "Hints", e);
            }
        }
        else
        {
            try { page.Hints(PageHints, Ctx); }
            catch (Exception e)
            {
                PageHints.Clear();
                PageFault(section, page, "Hints", e);
            }
        }
        bool back, step;
        using (Fade(ui, alpha)) (back, step) = Footer(ui, L, dy, modal is not null, interactive);
        _holdKeys = Ctx.HoldsKeys;
        if (interactive) Input(ui, now, modal is not null, back, step);
        if (_equipmentClick is { } expected && interactive && _open && section == Nav.Section &&
            !Ctx.HoldsKeys && modal == null && _request == null)
        {
            _equipmentClick = null;
            try
            {
                EquipmentManager.FromShell(expected, () =>
                {
                    CloseNow(now, asked: true);
                    Motion.Stop(); // no closing shell frames underneath a new input owner
                });
            }
            catch (Exception e) { UiEngine.Log(LogLevel.Warn, $"Equipment entry unavailable: {e.Message}"); }
        }
        _equipmentClick = null;
    }

    // the page drawn last (null: none since the shell opened); told IKilnPage.Hidden when another takes its place or the shell
    // closes or turns off
    private static IKilnPage? _shown;

    /// <summary>The page shown this frame (null: none, the shell closed or turned off): the one shown before is told
    /// <see cref="IKilnPage.Hidden"/> when it is another. Render thread.</summary>
    internal static void Showing(IKilnPage? page)
    {
        if (!ReferenceEquals(page, _shown)) HideShown(page);
    }

    /// <summary>Body draws <paramref name="page"/> this frame: it is the page shown while the shell is open
    /// (<paramref name="interactive"/>). The closing motion draws it once more after CloseNow told it Hidden: those frames
    /// do not show it again, or it would be told a second time when the shell next opens on another section, or turns off,
    /// without having been shown in between.</summary>
    internal static void Drawing(IKilnPage page, bool interactive)
    {
        if (interactive) Showing(page);
    }

    private static void HideShown(IKilnPage? next)
    {
        var was = _shown;
        _shown = next;
        if (was is null) return;
        try
        {
            was.Hidden();
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Warn, $"the Kiln menu's {was.Section} page failed as it was left: {e.Message}");
        }
    }

    private static void DrawPage(UiDraw ui, IKilnPage page, ShellSection section)
    {
        var c = ui.Cursor;
        ui.SetCursor(Ctx.Content.X - c.WindowX, Ctx.Content.Y - c.WindowY);
        try
        {
            page.Draw(ui, Ctx);
        }
        catch (Exception e)
        {
            if (page is ShellLegacyPage) throw;  // today's page: the shell as a whole steps aside (Frame)
            PageFault(section, page, "Draw", e);  // the redesign's page: today's page takes the section over
        }
    }

    // Shell keys after the page drew (it may hold them): Q / E, LB / RB, Back from the window thread or the Back hint,
    // and Mouse4 / Mouse5 session history navigation.
    private static void Input(UiDraw ui, double now, bool modal, bool backClicked, bool stepClicked)
    {
        var queued = Interlocked.Exchange(ref _steps, 0);
        var lb = ui.KeyPressed(UiKey.GamepadLB, claim: true);
        var rb = ui.KeyPressed(UiKey.GamepadRB, claim: true);
        var handled = _unclaimedBackHandled;
        var escape = !handled && ui.KeyPressed(UiKey.Escape);
        var padBack = !handled && _padBack;
        var mouseBack = !handled && ui.MouseBackPressed();
        var mouseForward = !handled && ui.MouseForwardPressed();
        var (back, steps) = ShellKeys.Press(ui.FrameNumber, Ctx.HoldsKeys, _heldKeysBefore, modal, _claimed, _backMuted, escape, padBack,
            backClicked, queued, lb, rb, stepClicked);
        var (historyBack, historyForward) = ShellKeys.MouseHistory(ui.FrameNumber, Ctx.HoldsKeys, _heldKeysBefore, modal, _backMuted,
            mouseBack, mouseForward);
        if (steps != 0 && Nav.Step(steps)) SectionChanged(now);
        if (back)
        {
            if (DoBack(now) == ShellBackStep.Close) CloseCore(now, asked: true, fromBack: true);
        }
        else if (historyBack)
        {
            DoMouseBack(now);
        }
        else if (historyForward)
        {
            DoMouseForward(now);
        }
        if (Ctx.Requested is { } go) Navigate(go.Section, go.Target, now);
        if (Ctx.CloseRequested && Nav.IsOpen) CloseNow(now, asked: true);
    }

    // ---- the pieces ----

    private static Color C(UiToken token, float alpha = 1)
    {
        var c = _t[token];
        var a = c.A * alpha * _alpha;
        return c.WithAlpha((byte)Math.Clamp(MathF.Round(a), 0, 255));
    }

    private static readonly UiToken[] AllTokens = Enum.GetValues<UiToken>();
    private static readonly UiTokenOverride FadeOverride = new();

    // Every colour token at alpha a for what is drawn in the scope (Kiln's widgets and styled text): the open / close fade.
    private static UiTokenScope Fade(UiDraw ui, float a)
    {
        if (a >= 0.999f) return default;
        foreach (var k in AllTokens)
        {
            var c = _t[k];
            FadeOverride.SetColor(k, c.WithAlpha((byte)Math.Clamp(MathF.Round(c.A * a), 0, 255)));
        }
        return ui.TokenOverride(FadeOverride);
    }

    private static readonly Dictionary<(GameTextStyle, UiToken, float), UiTokenOverride> Inks = [];
    private static uint _inksRevision = uint.MaxValue;

    // Styled text in another colour token (and tracking) than its style's: a cached token override for that pair.
    private static void Text(UiDraw ui, float x, float y, string text, GameTextStyle style, float size = 0, UiToken? ink = null,
        TextAlign align = TextAlign.Left, float? tracking = null)
    {
        if (string.IsNullOrEmpty(text)) return;
        var type = _t.TypeOf(style);
        if ((ink is null || ink == type.Color) && tracking is null)
        {
            ui.StyledText(x, y, text, style, size, align);
            return;
        }
        using (ui.TokenOverride(InkOf(style, ink ?? type.Color, tracking ?? type.Tracking)))
            ui.StyledText(x, y, text, style, size, align);
    }

    private static (float W, float H) Measure(UiDraw ui, string text, GameTextStyle style, float size = 0, float? tracking = null)
    {
        if (tracking is null) return ui.MeasureStyledText(text, style, size);
        using (ui.TokenOverride(InkOf(style, _t.TypeOf(style).Color, tracking.Value)))
            return ui.MeasureStyledText(text, style, size);
    }

    private static UiTokenOverride InkOf(GameTextStyle style, UiToken ink, float tracking)
    {
        if (_t.Revision != _inksRevision)
        {
            Inks.Clear();
            _inksRevision = _t.Revision;
        }
        if (!Inks.TryGetValue((style, ink, tracking), out var o))
            Inks[(style, ink, tracking)] = o = new UiTokenOverride().SetType(style, _t.TypeOf(style) with { Color = ink, Tracking = tracking });
        return o;
    }

    // The world dimmed by the shell itself (no kiln.screen backdrop): the scrim, a little darker at the top and the bottom.
    private static void FlatDim(UiDraw ui, float alpha)
    {
        float w = ui.Width, h = ui.Height;
        var scrim = _t[UiToken.Scrim];
        ui.DrawRect(UiLayer.Background, 0, 0, w, h, scrim.WithAlpha((byte)(scrim.A * 0.62f * alpha)));
        const int bands = 8;
        for (var i = 0; i < bands; i++)
        {
            var a = (byte)(scrim.A * 0.05f * (bands - i) * alpha);
            float y0 = MathF.Floor(h * 0.16f * i / bands), y1 = MathF.Floor(h * 0.16f * (i + 1) / bands);
            ui.DrawRect(UiLayer.Background, 0, y0, w, y1, scrim.WithAlpha(a));
            ui.DrawRect(UiLayer.Background, 0, h - y1, w, h - y0, scrim.WithAlpha(a));
        }
    }

    private static readonly UiNineSliceOptions Stretched = new() { Stretch = true };

    // The game's icons the shell draws (its configuration's fields: the reference pack's INDEX.md, the mock's ui.js): the
    // rail's sections in ShellSection order (Commands: the game's chat-text bubble; Hud: its location marker), then the header's
    // connection and world, the profile's.
    private static readonly string[] IconPaths =
    [
        "icons.crafting.essentials", "icons.genericIcons.settings", "icons.genericIcons.edit", "icons.genericIcons.dedicatedServer",
        "icons.genericIcons.protectionShield", "icons.journal.questIconBlacksmith", "icons.genericIcons.textEnabled",
        "icons.statusIcons.location", "icons.genericIcons.networkGood", "icons.baseInfo.iconFlameAltar", "icons.genericIcons.privateGame",
    ];

    private const int IconNetwork = ShellNav.Count, IconWorld = ShellNav.Count + 1, IconProfile = ShellNav.Count + 2;
    private static readonly bool[] IconSaid = new bool[ShellNav.Count + 3];

    /// <summary>The game's icon <paramref name="icon"/> (<see cref="IconPaths"/>), a white mask tinted. Where this game build
    /// has no such field or it does not load, a glyph Kiln draws stands in (never a blank), and kiln.log names the field once.
    /// Nothing while it loads (the first frames). Returns how it was drawn.</summary>
    private static UiArtState Icon(UiDraw ui, int icon, float x, float y, float size, Color tint)
    {
        var art = UiGameLook.ArtAt(IconPaths[icon]);
        if (art is { State: UiArtState.Ready } && ui.NineSlice(art, x, y, x + size, y + size, tint, UiLayer.Window, Stretched))
            return UiArtState.Ready;
        if (art is { State: UiArtState.Loading }) return UiArtState.Loading;
        if (!IconSaid[icon])
        {
            IconSaid[icon] = true;
            UiEngine.Log(LogLevel.Info, $"the game's icon {IconPaths[icon]} is {(art is null ? "not available" : art.State == UiArtState.Missing ? "not in this game build" : "not readable")}: the Kiln menu draws its own glyph there");
        }
        Glyph(ui, icon, x, y, size, tint);
        return art?.State ?? UiArtState.Missing;
    }

    // Kiln's own stand-in for a game icon, in the icon's tint: simple strokes that read at 23-30 units.
    private static void Glyph(UiDraw ui, int icon, float x, float y, float size, Color tint)
    {
        float u = size / 26f, cx = x + size / 2, cy = y + size / 2, t = Math.Max(1, 2 * u);
        switch (icon)
        {
            case IconNetwork:  // four rising bars
                for (var i = 0; i < 4; i++)
                {
                    var bx = x + (3 + i * 5.5f) * u;
                    ui.DrawRect(UiLayer.Window, bx, y + (20 - i * 5) * u, bx + 4 * u, y + 23 * u, tint);
                }
                return;
            case IconWorld:  // the ember diamond over a base
                Diamond(ui, cx, cy - 2 * u, 14 * u, tint);
                ui.DrawRect(UiLayer.Window, x + 5 * u, y + 20 * u, x + 21 * u, y + 22 * u, tint);
                return;
            case (int)ShellSection.Mods:  // a stack of three plates
                for (var i = 0; i < 3; i++) ui.DrawRect(UiLayer.Window, x + 4 * u, y + (5 + i * 7) * u, x + 22 * u, y + (5 + i * 7) * u + t, tint);
                return;
            case (int)ShellSection.Settings:  // a cog: a ring and its hub
                ui.DrawRect(UiLayer.Window, x + 5 * u, y + 5 * u, x + 21 * u, y + 21 * u, tint, 8 * u, t);
                ui.DrawRect(UiLayer.Window, cx - 3 * u, cy - 3 * u, cx + 3 * u, cy + 3 * u, tint, 3 * u);
                return;
            case (int)ShellSection.Keys:  // a key cap
                ui.DrawRect(UiLayer.Window, x + 4 * u, y + 6 * u, x + 22 * u, y + 20 * u, tint, 3 * u, t);
                ui.DrawRect(UiLayer.Window, x + 9 * u, y + 15 * u, x + 17 * u, y + 15 * u + t, tint);
                return;
            case (int)ShellSection.Server:  // two stacked server boxes
                ui.DrawRect(UiLayer.Window, x + 4 * u, y + 4 * u, x + 22 * u, y + 12 * u, tint, 2 * u, t);
                ui.DrawRect(UiLayer.Window, x + 4 * u, y + 14 * u, x + 22 * u, y + 22 * u, tint, 2 * u, t);
                return;
            case (int)ShellSection.Conflicts:  // a shield-like square with its rim
                ui.DrawRect(UiLayer.Window, x + 5 * u, y + 4 * u, x + 21 * u, y + 20 * u, tint, 4 * u, t);
                Diamond(ui, cx, y + 20 * u, 8 * u, tint);
                return;
            case (int)ShellSection.Commands:  // a chat bubble with two lines of text
                ui.DrawRect(UiLayer.Window, x + 3 * u, y + 4 * u, x + 23 * u, y + 18 * u, tint, 3 * u, t);
                ui.DrawRect(UiLayer.Window, x + 6 * u, y + 18 * u, x + 6 * u + t, y + 23 * u, tint);
                ui.DrawRect(UiLayer.Window, x + 8 * u, y + 9 * u, x + 18 * u, y + 9 * u + t, tint);
                ui.DrawRect(UiLayer.Window, x + 8 * u, y + 13 * u, x + 15 * u, y + 13 * u + t, tint);
                return;
            case (int)ShellSection.Hud:  // the screen with a panel moved into its corner
                ui.DrawRect(UiLayer.Window, x + 3 * u, y + 5 * u, x + 23 * u, y + 21 * u, tint, 2 * u, t);
                ui.DrawRect(UiLayer.Window, x + 6 * u, y + 8 * u, x + 12 * u, y + 12 * u, tint);
                ui.DrawRect(UiLayer.Window, x + 15 * u, y + 15 * u, x + 20 * u, y + 18 * u, tint);
                return;
            default:  // Tools, the profile: a square with a diamond inside
                ui.DrawRect(UiLayer.Window, x + 4 * u, y + 4 * u, x + 22 * u, y + 22 * u, tint, 2 * u, t);
                Diamond(ui, cx, cy, 8 * u, tint);
                return;
        }
    }

    private static void Diamond(UiDraw ui, float cx, float cy, float size, Color fill, Color? edge = null)
    {
        var art = UiGameLook.Art(UiArt.Diamond);
        var h = size / 2;
        if (art is { State: UiArtState.Ready })
        {
            if (edge is { } e)
            {
                ui.NineSlice(art, cx - h - 1, cy - h - 1, cx + h + 1, cy + h + 1, e, UiLayer.Window, Stretched);
                ui.NineSlice(art, cx - h + 1, cy - h + 1, cx + h - 1, cy + h - 1, fill, UiLayer.Window, Stretched);
            }
            else ui.NineSlice(art, cx - h, cy - h, cx + h, cy + h, fill, UiLayer.Window, Stretched);
            return;
        }
        var q = h * 0.72f;  // flat fallback: a small square
        ui.DrawRect(UiLayer.Window, cx - q, cy - q, cx + q, cy + q, edge ?? fill);
        if (edge is not null) ui.DrawRect(UiLayer.Window, cx - q + 1, cy - q + 1, cx + q - 1, cy + q - 1, fill);
    }

    private static UiImage? _mark;
    private static bool _markTried;

    // Kiln's launcher mark (Kiln's own art, shipped in Kiln.Ui), or an ember square when it cannot load.
    private static void Mark(UiDraw ui, float x, float y, float size)
    {
        if (!_markTried)
        {
            _markTried = true;
            try
            {
                using var st = typeof(KilnShell).Assembly.GetManifestResourceStream("Kiln.shell.kiln-mark.png");
                if (st is not null)
                {
                    using var ms = new MemoryStream();
                    st.CopyTo(ms);
                    _mark = Ui.LoadImage(ms.ToArray());
                }
            }
            catch (Exception e) { UiEngine.Log(LogLevel.Warn, "Kiln's mark did not load: " + e.Message); }
        }
        if (_mark is { } m && ui.NineSliceImage(m, x, y, x + size, y + size, Stretched, Color.White.WithAlpha((byte)(255 * _alpha)))) return;
        ui.DrawRect(UiLayer.Window, x, y, x + size, y + size, C(UiToken.Ember), 6 * size / 43);
    }

    // ---- header ----

    private static EquipmentLauncher.Gesture _equipmentGesture;
    private static EquipmentSheet? _equipmentSheet, _equipmentClick;
    private static ulong _equipmentFrame;

    private static float EquipmentEntry(UiDraw ui, float left, float right, float top, float bottom, bool allowed)
    {
        _equipmentClick = null;
        try
        {
            var sheet = allowed && UiWidgets.Input.Device == UiInputDevice.KeyboardMouse
                ? EquipmentManager.ShellSheet() : null;
            if (sheet == null || sheet != _equipmentSheet || ui.FrameNumber != _equipmentFrame + 1)
                _equipmentGesture = default;
            _equipmentSheet = sheet;
            _equipmentFrame = ui.FrameNumber;
            if (sheet == null) return right;
            var plan = EquipmentLauncher.DrawInStrip(ui, left, right, top, bottom, KilnText.T("equipment_manager.heading_equipment"), KilnText.T("equipment_manager.click"), false, false);
            var pointer = ui.Pointer;
            if (_equipmentGesture.Update(plan, pointer != null && UiNative.IsWindowHovered() == true,
                ui.ButtonHeld(), pointer?.X ?? -1, pointer?.Y ?? -1)) _equipmentClick = sheet;
            return plan is { } p ? p.Bounds.X - 12 * ui.Scale : right;
        }
        catch (Exception) { _equipmentGesture = default; _equipmentSheet = null; return right; }
    }

    private static void Header(UiDraw ui, in ShellLayout L, float dy, bool equipment)
    {
        var s = L.Scale;
        var r = L.Header;
        float y0 = r.Y + dy, y1 = r.Bottom + dy, w = ui.Width;
        ui.DrawRect(UiLayer.Window, 0, y0, w, y1, C(UiToken.Bar));
        ui.DrawRect(UiLayer.Window, 0, y1 - 1 * s, w, y1, C(UiToken.Divider, 0.37f));
        var cy = y0 + r.Height / 2;
        var x = L.Inset;
        Mark(ui, x, cy - 21.5f * s, 43 * s);
        x += (43 + 19) * s;
        var brand = KilnText.T("shell.brand");
        var (bw, bh) = Measure(ui, brand, GameTextStyle.UiScreenTitle, 42, 0.12f);
        Text(ui, x, cy - bh / 2, brand, GameTextStyle.UiScreenTitle, 42, UiToken.Ink, tracking: 0.12f);
        var threadX0 = x + bw + 38 * s;
        var metaX0 = Meta(ui, w - L.Inset, cy, s);
        var threadX1 = metaX0 < w - L.Inset ? metaX0 - 38 * s : w - L.Inset;
        threadX1 = EquipmentEntry(ui, threadX0, threadX1, y0, y1, equipment);
        if (threadX1 - threadX0 > 40 * s)
        {
            ui.DrawRect(UiLayer.Window, threadX0, cy - 0.5f * s, threadX1, cy + 0.5f * s, C(UiToken.Divider, 0.6f));
            Diamond(ui, threadX0, cy, 6 * s, C(UiToken.Divider));
            Diamond(ui, threadX1, cy, 6 * s, C(UiToken.Divider));
            Diamond(ui, (threadX0 + threadX1) / 2, cy, 11 * s, C(UiToken.Bar), C(UiToken.Divider));
        }
    }

    // The world and the connection, right-aligned to `right`; returns where they start (right: nothing to show).
    private static float Meta(UiDraw ui, float right, float cy, float s)
    {
        var (state, ink, known) = Connection();
        string? world = null;
        WorldName(ref world);
        world ??= known;
        var x = right;
        if (state is not null)
        {
            var (tw, th) = Measure(ui, state, GameTextStyle.UiSecondary, 20);
            x -= tw;
            Text(ui, x, cy - th / 2, state, GameTextStyle.UiSecondary, 20, UiToken.Sub);
            x -= (13 + 23) * s;
            Icon(ui, IconNetwork, x, cy - 11.5f * s, 23 * s, C(ink));
        }
        if (world is { Length: > 0 })
        {
            if (state is not null)
            {
                x -= 18 * s;
                ui.DrawRect(UiLayer.Window, x, cy - 12 * s, x + 1 * s, cy + 12 * s, C(UiToken.Rule));
                x -= 18 * s;
            }
            var (tw, th) = Measure(ui, world, GameTextStyle.UiControl, 23);
            x -= tw;
            Text(ui, x, cy - th / 2, world, GameTextStyle.UiControl, 23, UiToken.Ink);
            x -= (13 + 29) * s;
            Icon(ui, IconWorld, x, cy - 14.5f * s, 29 * s, C(UiToken.Trim));
        }
        return x;
    }

    /// <summary>The header's connection, in the shell's terms.</summary>
    internal enum ShellConnection
    {
        /// <summary>Nothing to say: the main menu, a game of one's own without Kiln's network.</summary>
        None = 0,
        Connected = 1,
        Vanilla = 2,
        Refused = 3,
        Joining = 4,
        Hosting = 5,
    }

    /// <summary>Tests and the preview's plates: the header's world name and connection in place of what Kiln.Network knows
    /// (null: Kiln.Network's).</summary>
    internal static (string? World, ShellConnection Connection)? MetaOverride;

    private static (string? Words, UiToken Ink, string? World) _connection;
    private static double _connectionAt = double.NegativeInfinity;

    // The connection in a player's words and the world's name Kiln knows, read twice a second (Network.Status builds its
    // peer lists, the host's name may read a file's time each time they are asked).
    private static (string? Words, UiToken Ink, string? World) Connection()
    {
        if (MetaOverride is { } o) return (Words(o.Connection).Words, Words(o.Connection).Ink, o.World);
        var now = Clock.Elapsed.TotalMilliseconds;
        if (now - _connectionAt < 500) return _connection;
        _connectionAt = now;
        var (state, world) = ConnectionNow();
        var (words, ink) = Words(state);
        return _connection = (words, ink, world);
    }

    /// <summary>The words and colour of a connection.</summary>
    internal static (string? Words, UiToken Ink) Words(ShellConnection c) => c switch
    {
        ShellConnection.Connected => (KilnText.T("shell.meta.connected"), UiToken.Ok),
        ShellConnection.Vanilla => (KilnText.T("shell.meta.vanilla"), UiToken.Warn),
        ShellConnection.Refused => (KilnText.T("shell.meta.refused"), UiToken.Bad),
        ShellConnection.Joining => (KilnText.T("shell.meta.joining"), UiToken.Sub),
        ShellConnection.Hosting => (KilnText.T("shell.meta.hosting"), UiToken.Ok),
        _ => (null, UiToken.Sub),
    };

    // The connection: a server Kiln speaks with (the name it advertised), a vanilla one, a refusal, joining; hosting (the
    // name this server gives itself: network.json serverName, else enshrouded_server.json). A game of one's own has no name
    // Kiln knows yet (the WorldName hook can give one).
    private static (ShellConnection State, string? World) ConnectionNow()
    {
        try
        {
            if (Network.Server is { } srv)
            {
                var named = Network.ServerAdvert?.ServerName;
                return (srv.State switch
                {
                    NetPeerState.Ready => ShellConnection.Connected,
                    NetPeerState.Vanilla => ShellConnection.Vanilla,
                    NetPeerState.Rejected => ShellConnection.Refused,
                    _ => ShellConnection.Joining,
                }, string.IsNullOrWhiteSpace(named) ? null : named);
            }
            if (Network.Status is { ServerRole: true } st && st.Available) return (ShellConnection.Hosting, Network.ServerName);
        }
        catch (Exception) { }  // Kiln.Network not started (the main menu of an early start)
        return (ShellConnection.None, null);
    }

    // ---- rail ----

    private static readonly string[] RailIds =
    [
        "##kiln.shell.mods", "##kiln.shell.settings", "##kiln.shell.keys", "##kiln.shell.server", "##kiln.shell.conflicts", "##kiln.shell.tools",
        "##kiln.shell.commands", "##kiln.shell.hud",
    ];

    internal static string SectionName(ShellSection s) => s switch
    {
        _ when ShellNav.IsMod(s) => Provided(s) is ModMenuPage m ? m.Entry.Title : KilnText.T("shell.sections.mods"),
        ShellSection.Mods => KilnText.T("shell.sections.mods"),
        ShellSection.Settings => KilnText.T("shell.sections.settings"),
        ShellSection.Keys => KilnText.T("shell.sections.keys"),
        ShellSection.Server => KilnText.T("shell.sections.server"),
        ShellSection.Conflicts => KilnText.T("shell.sections.conflicts"),
        ShellSection.Commands => KilnText.T("shell.sections.commands"),
        ShellSection.Hud => KilnText.T("shell.sections.hud"),
        _ => KilnText.T("shell.sections.tools"),
    };

    private static void Rail(UiDraw ui, in ShellLayout L, float dy, bool interactive, double now)
    {
        var s = L.Scale;
        var r = L.Rail;
        float x0 = r.X, y0 = r.Y + dy, x1 = r.Right, y1 = r.Bottom + dy;
        ui.DrawRect(UiLayer.Window, x0, y0, x1, y1, C(UiToken.Rail));
        ui.DrawRect(UiLayer.Window, x0, y0, x1, y0 + 1 * s, C(UiToken.Divider));
        // the rows' heights give way on a short canvas (a large Kiln size), the profile only shows with room for it; with mods'
        // sections listed the rows give way down to RailMinFit, then the rail scrolls
        int rows = 0, mods = 0;
        foreach (var sec in Nav.Order)
        {
            if (!OnRail(sec)) continue;
            rows++;
            if (ShellNav.IsMod(sec)) mods++;
        }
        _railText = RailTextSize(ui, (x1 - x0) - (RailName + 24) * s);
        var developer = Nav.IsListed(ShellSection.Tools);
        var height = (y1 - y0) / s;
        var (fit, profile) = ShellLayout.RailFit(height, rows, developer, mods > 0);
        var v = fit * s;  // pixels per unit down the rail
        int hover, focus;
        if (!ShellLayout.RailScrolls(height, rows, developer, mods > 0)) (hover, focus) = RailRows(ui, x0, x1, y0, v, s, interactive, now, false);
        else (hover, focus) = RailScrolled(ui, x0, y0, x1, y1, v, s, interactive, now);
        if (interactive)
        {
            if (hover >= 0 && hover != _railHover) UiGameLook.PlaySound(UiSound.Hover);
            if (focus >= 0 && focus != _railFocus && _navVisible) UiGameLook.PlaySound(UiSound.Focus);
        }
        _railHover = hover;
        _railFocus = focus;
        if (profile) Profile(ui, x0, x1, y1, s);
    }

    // the section the scrolled rail last brought into view (-1: none since the shell opened)
    private static int _railRevealed = -1;

    // The rail's rows in a scrolling region of the rail's size (mods' sections listed and the rows do not fit at RailMinFit):
    // the mouse wheel scrolls it, keyboard and controller focus scroll to the row they reach, the section shown is brought
    // into view when it changes, and a thin thumb at the rail's right edge shows where the view is.
    private static (int Hover, int Focus) RailScrolled(UiDraw ui, float x0, float y0, float x1, float y1, float v, float s,
        bool interactive, double now)
    {
        var c = ui.Cursor;
        ui.SetCursor(x0 - c.WindowX, y0 - c.WindowY + c.ScrollY);
        int hover = -1, focus = -1;
        float scroll = 0, max = 0;
        using (ui.PushColor(UiColorSlot.ChildBg, Color.Black.WithAlpha(0)))
        using (ui.PushVar(UiStyleVar.WindowPadding, 0, 0))
        {
            try
            {
                if (ui.BeginChild("kiln.shell.rail", x1 - x0, y1 - y0, UiChildFlags.NavFlattened, UiWindowFlags.NoScrollbar))
                {
                    var cc = ui.Cursor;
                    scroll = cc.ScrollY;
                    max = cc.ScrollMaxY;
                    (hover, focus) = RailRows(ui, x0, x1, y0 - scroll, v, s, interactive, now, true);
                }
            }
            finally
            {
                ui.EndChild();
            }
        }
        if (max > 0.5f)
        {
            float tx = x1 - 6 * s, ty0 = y0 + 8 * s, ty1 = y1 - 8 * s, view = ty1 - ty0;
            if (view > 0)
            {
                ui.DrawRect(UiLayer.Window, tx, ty0, tx + 3 * s, ty1, C(UiToken.Field));
                var thumb = Math.Max(36 * s, view * (y1 - y0) / (y1 - y0 + max));
                var ty = ty0 + (view - thumb) * Math.Clamp(scroll / max, 0, 1);
                ui.DrawRect(UiLayer.Window, tx, ty, tx + 3 * s, ty + thumb, C(UiToken.ScrollThumb));
            }
        }
        return (hover, focus);
    }

    // The rail's captions and rows from `top` (screen pixels; inside the scrolling region its scroll is taken off already):
    // Game menu, Kiln's own sections up to Conflicts (Commands among them in a world), the Mods caption and the mods' sections (when any is listed), the
    // Developer caption and Tools. Returns the hovered and the focused row's section (-1: none).
    private static (int Hover, int Focus) RailRows(UiDraw ui, float x0, float x1, float top, float v, float s, bool interactive,
        double now, bool scrolled)
    {
        Text(ui, x0 + 24 * s, top + 31 * v, KilnText.T("shell.rail.game_menu"), GameTextStyle.UiCaption, 15);
        var y = top + ShellLayout.RailTop * v;
        var hover = -1;
        var focus = -1;
        var modsSaid = false;
        foreach (var sec in Nav.Order)
        {
            if (!OnRail(sec)) continue;
            if (sec == ShellSection.Tools) y = RailCaption(ui, x0, x1, y, v, s, KilnText.T("shell.rail.developer"));
            else if (ShellNav.IsMod(sec) && !modsSaid)
            {
                modsSaid = true;
                y = RailCaption(ui, x0, x1, y, v, s, KilnText.T("shell.rail.mods"));
            }
            var reveal = scrolled && Nav.Section == sec && (int)sec != _railRevealed;
            var (hovered, focused) = RailRow(ui, sec, x0, y, x1 - x0, ShellLayout.RailRow * v, s, interactive, now, reveal);
            if (reveal) _railRevealed = (int)sec;
            if (hovered) hover = (int)sec;
            if (focused) focus = (int)sec;
            y += ShellLayout.RailRow * v;
        }
        return (hover, focus);
    }

    // A row the rail draws: a listed section; a mod's only while its section is still added (one that went during this frame,
    // Dispose or an unload on another thread, has no row until the next frame's sync takes it off the rail).
    private static bool OnRail(ShellSection sec) => Nav.IsListed(sec) && (!ShellNav.IsMod(sec) || Provided(sec) is ModMenuPage);

    // A caption's block on the rail (Developer before Tools, Mods before the mods' sections): a rule, the caption; returns where
    // the next row starts.
    private static float RailCaption(UiDraw ui, float x0, float x1, float y, float v, float s, string caption)
    {
        var ly = y + 22 * v;
        ui.DrawRect(UiLayer.Window, x0 + 24 * s, ly, x1 - 24 * s, ly + 1 * s, C(UiToken.Rule));
        Text(ui, x0 + 24 * s, ly + 22 * v, caption, GameTextStyle.UiCaption, 15);
        return ly + (ShellLayout.RailDeveloper - 22) * v;
    }

    private static (bool Hovered, bool Focused) RailRow(UiDraw ui, ShellSection sec, float x, float y, float w, float h, float s,
        bool interactive, double now, bool reveal = false)
    {
        var selected = Nav.Section == sec;
        var mod = ShellNav.IsMod(sec) ? (Provided(sec) as ModMenuPage)?.Entry : null;
        var c = ui.Cursor;
        ui.SetCursor(x - c.WindowX, y - c.WindowY + c.ScrollY);  // the scroll: inside the rail's scrolling region
        var clear = Color.Black.WithAlpha(0);
        bool clicked;
        UiItem it;
        using (ui.PushColor(UiColorSlot.Header, clear))
        using (ui.PushColor(UiColorSlot.HeaderHovered, clear))
        using (ui.PushColor(UiColorSlot.HeaderActive, clear))
        using (ui.PushColor(UiColorSlot.NavCursor, clear))  // the shell draws its own focus outline
        {
            clicked = ui.Selectable(mod?.RailId ?? (ShellNav.IsMod(sec) ? "##kiln.shell.mod" : RailIds[(int)sec]), selected, w, h);
            it = ui.LastItem;
            if (reveal) ui.ScrollHere(0.5f);  // the section shown, brought into the scrolled rail's view
        }
        var hovered = interactive && it.Hovered;
        var focused = interactive && it.Focused;
        if (selected)
        {
            ui.DrawRect(UiLayer.Window, x, y, x + w, y + h, C(UiToken.Selected));
            // the mock's band: the selected bar's gold at a third, fading out to the right (style.css .navrow.selected:before)
            var band = UiGameLook.Art(UiArt.GradientRight);
            if (band is { State: UiArtState.Ready }) ui.NineSlice(band, x, y, x + w, y + h, C(UiToken.SelectedBar, 0.33f), UiLayer.Window, Stretched);
            ui.DrawRect(UiLayer.Window, x, y, x + 3 * s, y + h, C(UiToken.SelectedBar));
        }
        else if (hovered) ui.DrawRect(UiLayer.Window, x, y, x + w, y + h, C(UiToken.Hover));
        if (focused && _navVisible)
        {
            if (UiWidgets.Available) ui.FocusRing(x, y, x + w, y + h);  // the widget set's outline
            else
            {
                var o = (_t.Metric(UiMetric.FocusOffset) + _t.Metric(UiMetric.FocusWidth) / 2) * s;
                ui.DrawRect(UiLayer.Window, x - o, y - o, x + w + o, y + h + o, C(UiToken.Gold), 0, _t.Metric(UiMetric.FocusWidth) * s);
            }
        }
        var ink = selected || hovered ? UiToken.Ink : UiToken.Sub;
        var cy = y + h / 2;
        if (mod is not null) ModIconOnRail(ui, mod, x + 24 * s, cy - 13 * s, 26 * s, selected || hovered ? 1f : 0.8f, selected ? C(UiToken.Trim) : C(ink, 0.8f));
        else if (ShellNav.IsMod(sec)) Glyph(ui, (int)ShellSection.Tools, x + 24 * s, cy - 13 * s, 26 * s, C(ink, 0.8f));  // went this instant
        else Icon(ui, (int)sec, x + 24 * s, cy - 13 * s, 26 * s, selected ? C(UiToken.Trim) : C(ink, 0.8f));
        var badge = 0;
        var page = PageFor(sec);
        try { badge = page.Badge; }
        catch (Exception e) { PageFault(sec, page, "Badge", e); }
        var attention = false;
        if (badge <= 0)
        {
            try { attention = page.AttentionDot; }
            catch (Exception e) { PageFault(sec, page, "AttentionDot", e); }
        }
        var badgeW = 0f;
        if (badge > 0)
        {
            var t = BadgeText(sec, badge);
            var (bw, bh) = ui.MeasureStyledText(t, GameTextStyle.UiSecondary, 18);
            badgeW = bw + 8 * s;
            Text(ui, x + w - 24 * s, cy - bh / 2, t, GameTextStyle.UiSecondary, 18, UiToken.Warn, TextAlign.Right);
        }
        else if (attention)
        {
            var pulse = PageKeys.EmberPulse(now, _t.ReducedMotion);
            var dotSize = 9 * s;
            var dx = x + w - 24 * s - dotSize / 2;
            AttentionDot(ui, dx, cy, dotSize, pulse);
            badgeW = dotSize + 8 * s;
        }
        // a mod's title or a section's name is cut with "…" if it would run into the badge, attention dot, or rail's edge
        var nameRoom = (x + w - 24 * s - badgeW - (x + RailName * s)) * (RailText / _railText);  // the names are measured at the full size
        var name = mod is null ? FitRailLabel(ui, SectionName(sec), nameRoom) : RailTitle(ui, mod, nameRoom);
        var (_, th) = ui.MeasureStyledText(name, GameTextStyle.UiBody, _railText);
        Text(ui, x + RailName * s, cy - th / 2, name, GameTextStyle.UiBody, _railText, ink);
        if (clicked && interactive)
        {
            if (sec == Nav.Section)
            {
                Nav.Go(sec);  // chosen again: the page may go back to its root (Settings' directory)
                UiGameLook.PlaySound(UiSound.Confirm);
            }
            else Go(sec, now);
        }
        return (hovered, focused);
    }

    private static readonly int[] BadgeShown = new int[ShellNav.Capacity];
    private static readonly string?[] BadgeTexts = new string?[ShellNav.Capacity];

    // An orange ember attention dot at the rail row's right end, with a soft pulsing halo.
    private static void AttentionDot(UiDraw ui, float cx, float cy, float size, float pulse)
    {
        var glowSize = size * (2.2f + 0.5f * pulse);
        var glowColor = C(UiToken.Ember, 0.24f + 0.24f * pulse);
        var glow = UiGameLook.Art(UiArt.SoftGlow);
        if (!(glow is { State: UiArtState.Ready } &&
              ui.NineSlice(glow, cx - glowSize / 2, cy - glowSize / 2, cx + glowSize / 2, cy + glowSize / 2, glowColor, UiLayer.Window, Stretched)))
            ui.DrawRect(UiLayer.Window, cx - glowSize / 2, cy - glowSize / 2, cx + glowSize / 2, cy + glowSize / 2, glowColor, glowSize / 2);

        var dotColor = C(UiToken.Ember, 0.78f + 0.22f * pulse);
        var circle = UiGameLook.Art(UiArt.Circle);
        if (!(circle is { State: UiArtState.Ready } &&
              ui.NineSlice(circle, cx - size / 2, cy - size / 2, cx + size / 2, cy + size / 2, dotColor, UiLayer.Window, Stretched)))
            ui.DrawRect(UiLayer.Window, cx - size / 2, cy - size / 2, cx + size / 2, cy + size / 2, dotColor, size / 2);
    }

    // The rail's names: where they start in a row and their size, in units. Every row has the same size: smaller than RailText only
    // in a language where one of Kiln's own section names would not fit the rail ("Configuración"), and never under RailTextMin.
    private const float RailName = 67, RailText = 26, RailTextMin = 20;
    private static float _railText = RailText;

    private static float RailTextSize(UiDraw ui, float room)
    {
        if (!(room > 0)) return RailText;
        var widest = 0f;
        foreach (var sec in Nav.Order)
            if (!ShellNav.IsMod(sec) && OnRail(sec)) widest = Math.Max(widest, ui.MeasureStyledText(SectionName(sec), GameTextStyle.UiBody, RailText).Width);
        return RailTextFor(widest, room);
    }

    /// <summary>The rail's text size for its widest name (<paramref name="widest"/> pixels at <see cref="RailText"/>) in
    /// <paramref name="room"/> pixels: a whole unit, so one size serves every row.</summary>
    internal static float RailTextFor(float widest, float room) =>
        widest <= room ? RailText : Math.Clamp(MathF.Floor(RailText * room / widest), RailTextMin, RailText);

    private static string FitRailLabel(UiDraw ui, string title, float width)
    {
        if (!(width > 0) || ui.MeasureStyledText(title, GameTextStyle.UiBody, RailText).Width <= width) return title;
        return TextFit.Ellipsize(title, width, t => ui.MeasureStyledText(t, GameTextStyle.UiBody, RailText).Width);
    }

    /// <summary>Tests: draws one rail row with the current look tokens at <paramref name="now"/> ms.</summary>
    internal static void RailRowForTests(UiDraw ui, ShellSection sec, float x, float y, float w, float h, float s, double now)
    {
        _t = UiGameLook.Tokens;
        _alpha = 1;
        _railText = RailTextSize(ui, w - (RailName + 24) * s);  // as Rail does, not what another language's rail left
        RailRow(ui, sec, x, y, w, h, s, interactive: true, now);
    }

    // A rail entry's number as text, made again only when it changes (not a string a frame).
    private static string BadgeText(ShellSection sec, int n)
    {
        var i = (int)sec;
        if (BadgeTexts[i] is not { } text || BadgeShown[i] != n)
        {
            BadgeShown[i] = n;
            BadgeTexts[i] = text = n > 99 ? "99+" : n.ToString(System.Globalization.CultureInfo.CurrentCulture);
        }
        return text;
    }

    // A mod's section's picture on its rail row (its own icon, else its mod's): the picture in its own colours, a little dimmed
    // while the row is neither chosen nor hovered; Kiln's square glyph in the row's tint until it loads, or when it cannot.
    private static void ModIconOnRail(UiDraw ui, MenuSections.Entry e, float x, float y, float size, float alpha, Color fallback)
    {
        if (MenuSections.PictureOf(e) is { } icon && ModIcons.Image(icon) is { } img &&
            ui.NineSliceImage(img, x, y, x + size, y + size, Stretched, Color.White.WithAlpha((byte)Math.Clamp(MathF.Round(255 * alpha * _alpha), 0, 255))))
            return;
        Glyph(ui, (int)ShellSection.Tools, x, y, size, fallback);
    }

    // A mod's section's title as the rail shows it in `width` pixels: whole, or cut with "…" (made again only when the width
    // changes).
    private static string RailTitle(UiDraw ui, MenuSections.Entry e, float width)
    {
        if (MathF.Abs(e.Fit.Width - width) < 0.5f) return e.Fit.Shown;
        var title = e.Title;
        if (ui.MeasureStyledText(title, GameTextStyle.UiBody, RailText).Width > width)
        {
            var cut = title.Length;
            string shown;
            do
            {
                cut--;
                if (cut > 1 && char.IsLowSurrogate(title[cut])) cut--;  // never half a character
                shown = title[..cut].TrimEnd() + "\u2026";
            }
            while (cut > 1 && ui.MeasureStyledText(shown, GameTextStyle.UiBody, RailText).Width > width);
            title = shown;
        }
        e.Fit = (width, title);
        return title;
    }

    private static string? _profileLine;
    private static string _profileShown = "";

    // The active profile at the rail's foot (the catalog's profile line, its "Profile: " words taken off).
    private static void Profile(UiDraw ui, float x0, float x1, float bottom, float s)
    {
        var line = ModCatalog.Snapshot(TimeSpan.FromSeconds(2)).Profile;
        if (string.IsNullOrEmpty(line)) return;
        if (!ReferenceEquals(line, _profileLine))
        {
            _profileLine = line;
            var template = KilnText.T("catalog.profile.name", ("name", "\u0001"));  // the words around the name
            var cut = template.IndexOf('\u0001');
            _profileShown = cut > 0 && line.StartsWith(template[..cut], StringComparison.Ordinal) ? line[cut..] : line;
        }
        var ly = bottom - 90 * s;
        ui.DrawRect(UiLayer.Window, x0 + 22 * s, ly, x1 - 22 * s, ly + 1 * s, C(UiToken.Rule));
        Icon(ui, IconProfile, x0 + 22 * s, ly + 33 * s, 30 * s, C(UiToken.Sub));
        Text(ui, x0 + 66 * s, ly + 18 * s, KilnText.T("shell.rail.profile"), GameTextStyle.UiCaption, 13);
        Text(ui, x0 + 66 * s, ly + 39 * s, _profileShown, GameTextStyle.UiListName, 21, UiToken.Ink);
    }

    // ---- hint bar ----

    private static readonly ShellHintList NoHints = new();

    // Returns whether the Back hint or the Sections hint was clicked.
    private static (bool Back, bool Step) Footer(UiDraw ui, in ShellLayout L, float dy, bool modal, bool interactive)
    {
        var s = L.Scale;
        var r = L.Footer;
        float y0 = r.Y + dy, y1 = r.Bottom + dy, w = ui.Width;
        ui.DrawRect(UiLayer.Window, 0, y0, w, y1, C(UiToken.Bar));
        ui.DrawRect(UiLayer.Window, 0, y0, w, y0 + 1 * s, C(UiToken.Divider, 0.85f));
        var cy = y0 + r.Height / 2;
        Diamond(ui, L.Inset + 3 * s, cy, 6 * s, C(UiToken.Ember));
        var words = new ShellHintWords(KilnText.T("shell.hints.sections"), KilnText.T("shell.hints.move"), KilnText.T("shell.hints.choose"),
            KilnText.T("shell.hints.back"));
        var bar = Bar;
        // the same lists every frame; Sections dims while a question is up or the page holds the keys (a text field, a key
        // capture: Q / E and LB / RB are its own then, ShellKeys.Steps)
        ShellHints.ComposeInto(bar, Devices.Device, PageHints, words, modal, held: Ctx.HoldsKeys);
        // kiln.ui.widgets' hint bar, right-aligned in the bar's free part: the last device's key caps or glyphs (it ships in
        // kiln-ui.dll beside kiln.ui.theme, which the shell needs: Usable)
        ShellHints.ToWidgetsInto(bar, WidgetHints, WidgetOwners);
        // the footer's line, cut with "…" a gap before where the hints start (their measure: a long translation or a large
        // Kiln size never runs under them); the bar from 360 units in at the most
        float lineX = L.Inset + 18 * s, barX0 = L.Inset + 360 * s, barX1 = w - L.Inset;
        var line = KilnText.T("shell.footer");
        var (lw, lh) = ui.MeasureStyledText(line, GameTextStyle.UiSecondary, 18);
        var room = Math.Max(barX0, barX1 - ui.MeasureHintBar(WidgetHints).Width) - 24 * s - lineX;
        if (lw > room) line = TextFit.Ellipsize(line, Math.Max(0, room), t => ui.MeasureStyledText(t, GameTextStyle.UiSecondary, 18).Width);
        Text(ui, lineX, cy - lh / 2, line, GameTextStyle.UiSecondary, 18, UiToken.Sub);
        ui.PlaceNextWidget(barX0, y0, barX1, y1);
        var hit = ui.HintBar(WidgetHints);
        if (!interactive || hit < 0 || hit >= WidgetOwners.Count || WidgetOwners[hit] is not (var k and >= 0)) return (false, false);
        return (bar[k].Action == ShellHintAction.Back, bar[k].With == ShellHintAction.Next);
    }

    private static readonly List<ShellHint> Bar = [];
    private static readonly List<UiHint> WidgetHints = [];
    private static readonly List<int> WidgetOwners = [];
}
