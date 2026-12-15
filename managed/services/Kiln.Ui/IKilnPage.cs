// SPDX-License-Identifier: MIT
// The Kiln shell's page contract (the in-game UI redesign, 0.2.0-dev.32.2; out/ui-foundation/PLAN.md section 3, lane C1).
// The shell (KilnShell.cs) owns the frame around the pages: the header, the section rail, the hint bar, open/close motion
// and sounds, the backdrop, LB/RB/Q/E, the B/Esc back stack and each section's focus memory (ShellNav.cs). A page owns
// what is inside its work area: it draws there, answers Back for its own layers (a modal, a capture, a text field, a detail
// pane), lists its hints, and reads or pushes its route (Settings: "" = the directory, "owner/<id>" = an owner's form).
//
// Plugging a page in (lanes C2-C5, without editing the shell's files): implement the section's partial method of
// KilnShell in your own file, e.g. in PageMods.cs
//     internal static partial class KilnShell { static partial void ModsPage(ref IKilnPage? page) => page = new PageMods(); }
// A section whose partial method is not implemented shows today's page (ShellLegacyPages, KilnShell.cs) until it is.
// Render thread only, unless a member says otherwise.
namespace Kiln;

/// <summary>The shell's sections (DESIGN.md "Information architecture"); the rail's order is ShellNav.Order. Tools sits under
/// the rail's "Developer" caption.</summary>
internal enum ShellSection
{
    Mods = 0,
    Settings = 1,
    Keys = 2,
    Server = 3,
    Conflicts = 4,
    Tools = 5,
    /// <summary>The commands the server shares with this player (PR #169, kiln#44; PageCommands.cs): after Server on the rail,
    /// listed only while the game is in a world.</summary>
    Commands = 6,
    /// <summary>The player's HUD editor (PageHud.cs): after Keys on the rail, listed only while the game is in a world. Its
    /// "Arrange on screen" opens the arrange mode over the play view (HudArrange.cs).</summary>
    Hud = 7,
}

/// <summary>How the current page came to be shown (<see cref="ShellPageContext.Entry"/>, the first frame only).</summary>
internal enum ShellEntry
{
    /// <summary>Nothing new this frame.</summary>
    None = 0,
    /// <summary>The shell opened on this section (Insert, a MODS entry, a programmatic open).</summary>
    Opened = 1,
    /// <summary>LB / RB, Q / E or the rail switched to this section.</summary>
    Switched = 2,
    /// <summary>The current section was chosen again on the rail (Settings goes back to its directory).</summary>
    Reselected = 3,
    /// <summary>The page pushed a route (<see cref="ShellPageContext.Push"/>).</summary>
    Pushed = 4,
    /// <summary>Back popped the page's route: it shows the parent again.</summary>
    Returned = 5,
    /// <summary>Another page or code asked for this section with a target (<see cref="IKilnPage.Open"/> ran first).</summary>
    Requested = 6,
}

/// <summary>The device the player used last (the hint bar's glyphs). Mouse use counts as the keyboard.</summary>
internal enum ShellDevice
{
    Keyboard = 0,
    Gamepad = 1,
}

/// <summary>One page of the shell. Implementations are Kiln.Ui's own (internal); one instance per section for the session.</summary>
internal interface IKilnPage
{
    /// <summary>The rail entry this page fills.</summary>
    ShellSection Section { get; }

    /// <summary>The small number at the rail entry's end (Conflicts: the records with overlaps), 0 for none. Read once a
    /// frame while the shell is shown.</summary>
    int Badge { get; }

    /// <summary>An orange attention dot at the rail entry's end (Keys: any active key clash). Read once a frame while the
    /// shell is shown.</summary>
    bool AttentionDot => false;

    /// <summary>Draws the page into <see cref="ShellPageContext.Content"/> (screen pixels; the work area right of the rail).
    /// Called inside the shell's window, after the shell placed the cursor there; the page makes its own child regions and
    /// draws everything it needs, at <see cref="ShellPageContext.Scale"/> pixels per UI unit. The rectangle already carries
    /// the section-change motion (an offset of a few units), so the page lays out from it and nothing else.</summary>
    void Draw(UiDraw ui, ShellPageContext ctx);

    /// <summary>B / Esc / the Back hint, asked before the shell's own steps. Answer true only when the press closed something
    /// of the page's that is open: its own dialog or confirmation, a capture, a raw view. Never for where the focus is (a
    /// search box, a detail pane beside its list): Back never just moves the focus (GitHub kiln#182). False lets the shell
    /// pop the page's route, else close.</summary>
    bool Back(ShellPageContext ctx);

    /// <summary>The page's own hints for this frame (Search, Scroll, a mod's Settings ...), left to right. The shell adds
    /// Sections before them and Choose and Back after them (<see cref="ShellHints.Compose"/>).</summary>
    void Hints(ShellHintList hints, ShellPageContext ctx);

    /// <summary>Shows <paramref name="target"/>, a page-defined address a programmatic open or another page asks for
    /// (Mods: "engine:shroudforge;mod:sf-id"; Settings: "owner:kiln"), before the page's next <see cref="Draw"/>. Push
    /// routes here as needed. False when the page does not know it (the section still shows, at its current route).</summary>
    bool Open(string target, ShellPageContext ctx);

    /// <summary>The page stopped being shown: another section (a switch, a route back to another page), the shell closed, or
    /// the shell turned itself off. Render thread, once per showing. A page applies what it holds (a value being typed, a drag)
    /// as losing the focus would, and hurries its saves: nothing waits for the page's next visit, which may never come (the
    /// game may quit first).</summary>
    void Hidden() { }

    /// <summary>Whether a remembered route and optional detail key are still valid in this session (e.g. the settings owner
    /// or mod is still loaded). False causes session history to skip the entry and reopen to fall back to the nearest valid
    /// parent.</summary>
    bool IsValidLocation(string route, string? detail) => true;

    /// <summary>Restores a remembered page-level detail selection (e.g. a mod in Mods) when session history or reopen lands
    /// on this page. Called on the render thread before the next <see cref="Draw"/>.</summary>
    void RestoreDetail(string? detail, ShellPageContext ctx) { }
}

/// <summary>A layer of the shell drawn over the page that takes Back first and traps input (the redesign's confirmation,
/// lane C5's ConfirmPanel, plate 11). Plugged in like a page: <c>static partial void ShellModal(ref IShellModal? modal)</c>.</summary>
internal interface IShellModal
{
    /// <summary>Something is shown now: the shell draws it after the page and gives it Back.</summary>
    bool Active { get; }

    /// <summary>Draws it over the whole shell (its own scrim and panel), on top of the page.</summary>
    void Draw(UiDraw ui, ShellPageContext ctx);

    /// <summary>B / Esc: the modal's safe choice (Cancel / Keep). True when it used it (it always should while
    /// <see cref="Active"/>).</summary>
    bool Back();

    /// <summary>The modal's hints while it is active (they replace the page's).</summary>
    void Hints(ShellHintList hints);
}

/// <summary>What a page knows about the shell and tells it, this frame. One instance for the session (the shell resets the
/// per-frame parts before each page draw).</summary>
internal sealed class ShellPageContext
{
    internal ShellPageContext(ShellNav nav) => Nav = nav;

    /// <summary>The shell's navigation model (sections, routes, focus memory).</summary>
    public ShellNav Nav { get; }

    /// <summary>The section shown.</summary>
    public ShellSection Section => Nav.Section;

    /// <summary>The page's route in this section: "" for its root, else what it pushed last.</summary>
    public string Route => Nav.Route;

    /// <summary>The page's work area in screen pixels (right of the rail, inside the bounded work area).</summary>
    public PageRect Content { get; internal set; }

    /// <summary>Pixels per UI unit (the game's pixels per unit times the player's Kiln size; <see cref="UiGameLook.Scale"/>).</summary>
    public float Scale { get; internal set; } = 1;

    /// <summary><paramref name="units"/> UI units in pixels.</summary>
    public float U(float units) => units * Scale;

    /// <summary>How this page came to be shown, on the first frame it is drawn that way; else <see cref="ShellEntry.None"/>.</summary>
    public ShellEntry Entry { get; internal set; }

    /// <summary>The device the player used last (hints, which focus visuals to draw).</summary>
    public ShellDevice Device { get; internal set; }

    /// <summary>Keyboard or controller navigation is in use (ImGui's nav highlight shows): focused rows draw the cream
    /// focus fill.</summary>
    public bool NavVisible { get; internal set; }

    /// <summary>Milliseconds since the shell started (a monotonic clock for a page's own motion).</summary>
    public double NowMs { get; internal set; }

    /// <summary>True when the letter key <paramref name="letter"/> (A to Z, no modifier) was pressed since the last frame,
    /// outside a text field, while the page did not hold the keys (last frame, nor this frame before this call:
    /// <see cref="HoldKeys"/>) and while no confirmation of the shell was up (<see cref="ModalUp"/>): Mods' S for a mod's
    /// settings. Q and E are the shell's.</summary>
    public bool Letter(char letter)
    {
        if (HoldsKeys) return false;
        var i = char.ToUpperInvariant(letter) - 'A';
        return i is >= 0 and < 26 && (_letters & (1 << i)) != 0;
    }

    /// <summary>The shell's modal (a confirmation) is up over the page this frame and has the input: the page draws behind
    /// it but acts on no key or controller button it reads itself (<see cref="UiDraw.KeyPressed"/>: X / Square, Y / Triangle).
    /// <see cref="Letter"/> already answers false then; Back, Q / E and LB / RB go to the modal or wait.</summary>
    public bool ModalUp { get; internal set; }

    private int _letters;

    internal void SetLetters(int mask) => _letters = mask;

    // ---- the page tells the shell (this frame) ----

    /// <summary>A text field or a key capture has the keyboard this frame: the shell leaves Q / E, LB / RB and its other
    /// shortcuts alone. Call it every frame it holds.</summary>
    public void HoldKeys() => HoldsKeys = true;

    internal bool HoldsKeys { get; private set; }

    /// <summary>True once when the shell wants the control <paramref name="key"/> focused (the section's remembered focus on
    /// return, the parent row after Back): focus it this frame (ImGui's SetKeyboardFocusHere / the widget's default-focus
    /// flag). A key the page no longer draws is dropped after a few frames for <see cref="WantsDefaultFocus"/>.</summary>
    public bool WantsFocus(string key) => Nav.TakeFocus(key);

    /// <summary>True once when the shell wants the page's default control focused (the selected row, the first field):
    /// nothing was remembered, or the remembered control is gone.</summary>
    public bool WantsDefaultFocus() => Nav.TakeDefaultFocus();

    /// <summary>Tells the shell that the control <paramref name="key"/> has the keyboard / controller focus (call it when a
    /// control reports focus). The shell remembers it for this section and route.</summary>
    public void Focused(string key) => Nav.Focused(key);

    /// <summary>Goes one level deeper in this page (Settings: an owner's form). Back pops it.</summary>
    public void Push(string route) => Nav.Push(route);

    /// <summary>Back to the page's root route (Settings: the directory).</summary>
    public void PopToRoot() => Nav.PopToRoot();

    /// <summary>Passively stamps the page's initial detail key onto the current route and history entry when none was recorded
    /// yet (no new history entry, never discards Forward).</summary>
    public void SyncDetail(string? detail) => Nav.SyncDetail(detail);

    /// <summary>Updates the current route and history entry's detail key in place before navigating away, so Back returns to
    /// the currently shown detail (no new history entry, never discards Forward).</summary>
    public void AnchorDetail(string? detail) => Nav.AnchorDetail(detail);

    /// <summary>Records an explicit detail selection (e.g. clicking a mod in Mods) as a history visit (duplicates ignored).</summary>
    public void VisitDetail(string? detail) => Nav.VisitDetail(detail);

    /// <summary>Shows another section, optionally with a target for its page (Mods' detail -> "Settings": Go(Settings,
    /// "owner:flame-altars")). Done after this page's draw.</summary>
    public void Go(ShellSection section, string? target = null) => Requested = (section, target);

    internal (ShellSection Section, string? Target)? Requested { get; private set; }

    /// <summary>Closes the shell (a menu entry that opens a mod's window; the game page leaves). Done after this draw.</summary>
    public void Close() => CloseRequested = true;

    internal bool CloseRequested { get; private set; }

    /// <summary>The shell's per-frame reset, before the page draws.</summary>
    internal void BeginFrame(ShellEntry entry)
    {
        Entry = entry;
        ModalUp = false;
        HoldsKeys = false;
        Requested = null;
        CloseRequested = false;
    }
}
