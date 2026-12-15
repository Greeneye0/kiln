// SPDX-License-Identifier: MIT
// The Kiln shell's navigation model, without drawing (tests use it; KilnShell.cs drives it; DESIGN.md "Controller and
// feedback", the mock's input.js):
//  - Kiln's own sections in the rail's order; LB / RB and Q / E step through the listed ones, wrapping. Commands (PR #169,
//    after Server) and Hud (the HUD editor, after Keys) are listed only while the game is in a world (KilnShell lists them),
//    so the main menu's rail is the six;
//  - after Conflicts, before Tools, the sections mods add (Ui.AddMenuSection, UiMenuSections.cs: slots Count and up, under the
//    rail's "Mods" caption), in the order KilnShell.SyncMenuSections gives; with none the rail is Kiln's own;
//  - per section a route stack (the page's depth: Settings' directory -> an owner's form), kept across section changes and
//    closing, so a return finds the page as it was;
//  - per section and route the control that had the focus last; a return, a pop or an open asks the page to focus it
//    again (or the page's default control when nothing was remembered or the control is gone);
//  - the back order for B / Esc, one step per press: the shell's modal, then the page's own open layer (a dialog, a
//    confirmation, a capture), then the route, then close. Where the focus is (page or rail, a list or its detail) is never
//    a step: Back never just moves the focus, so with nothing open the first press closes the menu (GitHub kiln#182: the
//    old "focus to the rail" step, with Dear ImGui clearing the focus on the same press, kept a controller player's B from
//    ever closing it);
//  - the open / close and section-change motion (220 ms rising 6 units, 150 ms easing in; content settling 6 units
//    sideways over 140 ms), immediate with the player's reduced motion.
// Render thread only (the shell's requests from other threads go through KilnShell.Request).
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface (UiTokens, UiMotion)

namespace Kiln;

/// <summary>What one press of Back did (<see cref="ShellNav.Back"/>).</summary>
internal enum ShellBackStep
{
    /// <summary>Nothing: the shell is not open.</summary>
    None = 0,
    /// <summary>The shell's modal took it (a confirmation's safe choice).</summary>
    Modal = 1,
    /// <summary>The page took it (its own layer).</summary>
    Page = 2,
    /// <summary>The page's route went one level up.</summary>
    Popped = 3,
    /// <summary>The shell closes (the caller runs the close).</summary>
    Close = 4,
}

/// <summary>The shell's sections, routes, focus memory and back order.</summary>
internal sealed class ShellNav
{
    /// <summary>The number of Kiln's own sections (<see cref="ShellSection"/>'s named values).</summary>
    public const int Count = 8;

    /// <summary>The slots for sections mods add (<see cref="ShellSection"/> values <see cref="Count"/> and up): the most the rail
    /// holds at once, every mod together (MenuSections.Total).</summary>
    public const int ModSlots = 16;

    /// <summary>Every section value the model knows: Kiln's own and the mods' slots.</summary>
    public const int Capacity = Count + ModSlots;

    /// <summary>A mod's section (a slot of Ui.AddMenuSection), not one of Kiln's own.</summary>
    public static bool IsMod(ShellSection s) => (int)s is >= Count and < Capacity;

    /// <summary>Frames a remembered focus may wait for its control before the page's default focus is asked instead.</summary>
    internal const int FocusPatience = 3;

    private readonly List<string>[] _stacks = new List<string>[Capacity];
    private readonly Dictionary<(ShellSection, string), string> _focus = [];
    // the mods' slots are listed only while a mod's section fills them; Commands and Hud only while KilnShell lists them (in a world)
    private uint _listed = ((1u << Count) - 1) & ~(1u << (int)ShellSection.Commands) & ~(1u << (int)ShellSection.Hud);
    // the rail's order: Kiln's own up to Conflicts, the mods' sections, then Tools
    private ShellSection[] _order = [ShellSection.Mods, ShellSection.Settings, ShellSection.Keys, ShellSection.Hud, ShellSection.Server,
        ShellSection.Commands, ShellSection.Conflicts, ShellSection.Tools];
    private string? _focusWant;  // "" = the page's default control, else a control's key; null = nothing asked
    private int _focusAge;
    private ShellEntry _entry;

    public ShellNav()
    {
        for (var i = 0; i < Capacity; i++) _stacks[i] = [];
    }

    /// <summary>The section shown (or shown last, while closed).</summary>
    public ShellSection Section { get; private set; } = ShellSection.Mods;

    /// <summary>The shell is open (in the model; the closing motion may still draw it).</summary>
    public bool IsOpen { get; private set; }

    /// <summary>The current section's route: "" at its root.</summary>
    public string Route => RouteOf(Section);

    /// <summary>How many routes the current section has pushed.</summary>
    public int Depth => _stacks[(int)Section].Count;

    /// <summary>A section's route.</summary>
    public string RouteOf(ShellSection s) => _stacks[(int)s] is { Count: > 0 } st ? st[^1] : "";

    /// <summary>The focus the page is asked for: null nothing, "" its default control, else a control's key.</summary>
    public string? FocusWanted => _focusWant;

    /// <summary>Whether a section is on the rail (Kiln's own are by default, Commands and Hud only once listed: KilnShell lists
    /// them while the game is in a world; a mod's slot while a section fills it).</summary>
    public bool IsListed(ShellSection s) => (int)s is >= 0 and < Capacity && (_listed & (1u << (int)s)) != 0;

    /// <summary>The rail's order, listed or not: Mods, Settings, Keys, Hud, Server, Commands, Conflicts, the mods' sections, Tools.</summary>
    public IReadOnlyList<ShellSection> Order => _order;

    /// <summary>The mods' sections on the rail, in their order (<paramref name="inOrder"/>: mod slots only), after Conflicts and
    /// before Tools. A slot in <paramref name="reset"/> holds another section than before (or none): its routes and focus memory
    /// go. When the section shown is no longer on the rail, or another section took its slot, Mods shows (as
    /// <see cref="SetListed"/>).</summary>
    public void SetModSections(IReadOnlyList<ShellSection> inOrder, IReadOnlyCollection<ShellSection> reset)
    {
        var mask = (1u << Count) - 1;
        var order = new List<ShellSection>(Count + inOrder.Count)
            { ShellSection.Mods, ShellSection.Settings, ShellSection.Keys, ShellSection.Hud, ShellSection.Server, ShellSection.Commands,
              ShellSection.Conflicts };
        foreach (var s in inOrder)
        {
            if (!IsMod(s) || (mask & (1u << (int)s)) != 0) continue;  // a slot once
            mask |= 1u << (int)s;
            order.Add(s);
        }
        order.Add(ShellSection.Tools);
        _order = [.. order];
        _listed = (_listed & ((1u << Count) - 1)) | (mask & ~((1u << Count) - 1));
        foreach (var s in reset)
        {
            if (!IsMod(s)) continue;
            _stacks[(int)s].Clear();
            foreach (var k in _focus.Keys.Where(k => k.Item1 == s).ToList()) _focus.Remove(k);
        }
        if (IsMod(Section) && (!IsListed(Section) || reset.Contains(Section)))
            Show(ShellSection.Mods, IsOpen ? ShellEntry.Switched : ShellEntry.None);
    }

    /// <summary>Puts a section on the rail or takes it off. Mods is always listed. Taking the current section off shows Mods.</summary>
    public void SetListed(ShellSection s, bool listed)
    {
        if (s == ShellSection.Mods || (int)s is < 0 or >= Capacity) return;
        _listed = listed ? _listed | (1u << (int)s) : _listed & ~(1u << (int)s);
        if (!listed && Section == s) Show(ShellSection.Mods, IsOpen ? ShellEntry.Switched : ShellEntry.None);
    }

    /// <summary>The listed section <paramref name="delta"/> steps from <paramref name="from"/> (LB / RB, Q / E), wrapping.</summary>
    public ShellSection Next(ShellSection from, int delta)
    {
        if (delta == 0) return from;
        var dir = Math.Sign(delta);
        var n = _order.Length;
        var at = Array.IndexOf(_order, from);
        if (at < 0) at = 0;  // a section no longer on the rail: from Mods
        for (var moved = 0; moved < Math.Abs(delta);)
        {
            at = ((at + dir) % n + n) % n;
            if (IsListed(_order[at])) moved++;  // Mods is always listed, so this ends
        }
        return _order[at];
    }

    /// <summary>Opens the shell, on <paramref name="section"/> when given (else where it was), and asks for the remembered
    /// focus there.</summary>
    public void Open(ShellSection? section = null)
    {
        IsOpen = true;
        if (section is { } s && IsListed(s)) Section = s;
        _entry = ShellEntry.Opened;
        AskFocus();
    }

    /// <summary>Tests: every section back at its root, no focus remembered.</summary>
    internal void ForgetRoutesForTests()
    {
        foreach (var st in _stacks) st.Clear();
        _focus.Clear();
        _focusWant = null;
    }

    /// <summary>Closes the shell. Sections, routes and the focus memory stay for the next open.</summary>
    public void Close()
    {
        IsOpen = false;
        _focusWant = null;
    }

    /// <summary>LB / RB, Q / E: <paramref name="delta"/> listed sections on. False when closed or nothing else is listed.</summary>
    public bool Step(int delta)
    {
        if (!IsOpen) return false;
        var to = Next(Section, delta);
        return to != Section && Go(to);
    }

    /// <summary>Shows <paramref name="section"/> (the rail, a page's <see cref="ShellPageContext.Go"/>). The section keeps its
    /// route; the focus remembered there is asked for. Choosing the current section again reports
    /// <see cref="ShellEntry.Reselected"/> and answers false (no switch: no sound, no motion).</summary>
    public bool Go(ShellSection section, ShellEntry how = ShellEntry.Switched)
    {
        if (!IsListed(section)) return false;
        if (section == Section && IsOpen && how == ShellEntry.Switched)
        {
            _entry = ShellEntry.Reselected;
            return false;
        }
        Show(section, how);
        return true;
    }

    private void Show(ShellSection section, ShellEntry how)
    {
        Section = section;
        _entry = how;
        if (IsOpen) AskFocus();
    }

    /// <summary>The page goes one level deeper. Its new route's remembered focus (or its default control) is asked for.</summary>
    public void Push(string route)
    {
        ArgumentNullException.ThrowIfNull(route);
        _stacks[(int)Section].Add(route);
        _entry = ShellEntry.Pushed;
        AskFocus();
    }

    /// <summary>One level up: false at the root. The parent's remembered focus (the row that opened the child) is asked for.</summary>
    public bool Pop()
    {
        var st = _stacks[(int)Section];
        if (st.Count == 0) return false;
        st.RemoveAt(st.Count - 1);
        _entry = ShellEntry.Returned;
        AskFocus();
        return true;
    }

    /// <summary>Back to the current section's root route (nothing when already there).</summary>
    public void PopToRoot()
    {
        var st = _stacks[(int)Section];
        if (st.Count == 0) return;
        st.Clear();
        _entry = ShellEntry.Returned;
        AskFocus();
    }

    /// <summary>The page reports that <paramref name="key"/> has the focus: remembered for this section and route.</summary>
    public void Focused(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _focus[(Section, Route)] = key;
        // the player moved on before a restore landed: theirs wins
        if (_focusWant is not null && _focusWant != key && _focusAge > 0) _focusWant = null;
    }

    /// <summary>The control remembered for a section and route, or null.</summary>
    public string? Remembered(ShellSection s, string route) => _focus.TryGetValue((s, route), out var k) ? k : null;

    /// <summary>True once when the focus asked for is <paramref name="key"/> (the page then focuses that control).</summary>
    public bool TakeFocus(string key)
    {
        if (_focusWant is null || _focusWant.Length == 0 || _focusWant != key) return false;
        _focusWant = null;
        return true;
    }

    /// <summary>True once when the page's default control is asked for.</summary>
    public bool TakeDefaultFocus()
    {
        if (_focusWant is not { Length: 0 }) return false;
        _focusWant = null;
        return true;
    }

    /// <summary>How the page was entered since the last call (read once a frame, before the page draws).</summary>
    public ShellEntry TakeEntry()
    {
        var e = _entry;
        _entry = ShellEntry.None;
        return e;
    }

    /// <summary>After the page drew: a remembered control that did not show up for <see cref="FocusPatience"/> frames gives
    /// way to the page's default control; a default nobody took is dropped after as long again.</summary>
    public void EndFrame()
    {
        if (_focusWant is null) return;
        if (++_focusAge < FocusPatience) return;
        _focusAge = 0;
        _focusWant = _focusWant.Length > 0 ? "" : null;
    }

    /// <summary>B / Esc / the Back hint, one step per press, the innermost open level first: the modal
    /// (<paramref name="modalTookIt"/>), the page's own open layer (<paramref name="pageTookIt"/>), the route, then close.
    /// Where the focus is never counts (GitHub kiln#182): with nothing open the first press closes, from the page, the rail
    /// or anywhere else, for the mouse, the keyboard and the controller alike. On <see cref="ShellBackStep.Close"/> the
    /// caller closes the shell (motion, sound, <see cref="Close"/>).</summary>
    public ShellBackStep Back(bool modalTookIt, bool pageTookIt)
    {
        if (!IsOpen) return ShellBackStep.None;
        if (modalTookIt) return ShellBackStep.Modal;
        if (pageTookIt) return ShellBackStep.Page;
        if (Pop()) return ShellBackStep.Popped;
        return ShellBackStep.Close;
    }

    /// <summary>The step kept the shell open: something was unwound (the sound is Back).</summary>
    public static bool Unwound(ShellBackStep step) => step is ShellBackStep.Modal or ShellBackStep.Page or ShellBackStep.Popped;

    private void AskFocus()
    {
        _focusWant = Remembered(Section, Route) ?? "";
        _focusAge = 0;
    }
}

/// <summary>The shell's motion: open, close and section change (DESIGN.md "Motion and sound"; the tokens'
/// <see cref="UiMotion"/> values, 0 with reduced motion).</summary>
internal sealed class ShellMotion
{
    /// <summary>Where the shell is in its life.</summary>
    public enum Phase
    {
        Closed = 0,
        Opening = 1,
        Open = 2,
        Closing = 3,
    }

    private double _t0, _sectionT0 = double.NegativeInfinity;
    private float _from;  // the alpha a reversed transition starts from

    public Phase State { get; private set; } = Phase.Closed;

    /// <summary>The shell draws: opening, open or closing.</summary>
    public bool Visible => State != Phase.Closed;

    /// <summary>Starts opening at <paramref name="nowMs"/> (from where a close had got to).</summary>
    public void Open(double nowMs, UiTokens t)
    {
        if (State is Phase.Open or Phase.Opening) return;
        _from = State == Phase.Closing ? Alpha(nowMs, t) : 0;
        _t0 = nowMs;
        State = t.Motion(UiMotion.OpenMs) > 0 ? Phase.Opening : Phase.Open;
    }

    /// <summary>Starts closing at <paramref name="nowMs"/> (from where an open had got to); with no close time (reduced
    /// motion) it is closed at once.</summary>
    public void Close(double nowMs, UiTokens t)
    {
        if (State is Phase.Closed or Phase.Closing) return;
        _from = State == Phase.Opening ? Alpha(nowMs, t) : 1;
        _t0 = nowMs;
        State = t.Motion(UiMotion.CloseMs) > 0 && _from > 0 ? Phase.Closing : Phase.Closed;
    }

    /// <summary>Closed at once, no motion (the shell turned itself off).</summary>
    public void Stop() => State = Phase.Closed;

    /// <summary>The section changed at <paramref name="nowMs"/>: the content settles from the side.</summary>
    public void SectionChanged(double nowMs) => _sectionT0 = nowMs;

    /// <summary>The shell's pose at <paramref name="nowMs"/>: its opacity and how many units below its place it is. Ends a
    /// finished transition (Opening -> Open, Closing -> Closed).</summary>
    public (float Alpha, float DropUnits) Pose(double nowMs, UiTokens t)
    {
        var openMs = t.Motion(UiMotion.OpenMs);
        var closeMs = t.Motion(UiMotion.CloseMs);
        var travel = t.Motion(UiMotion.OpenTravel);
        switch (State)
        {
            case Phase.Opening:
            {
                var e = t.Ease(UiEase.Standard, (float)(nowMs - _t0), openMs);
                if (e >= 1) State = Phase.Open;
                var a = _from + (1 - _from) * e;
                return (a, travel * (1 - a));
            }
            case Phase.Closing:
            {
                var e = t.Ease(UiEase.Close, (float)(nowMs - _t0), closeMs);
                if (e >= 1) State = Phase.Closed;
                var a = _from * (1 - e);
                return (a, travel * (1 - a));
            }
            case Phase.Open: return (1, 0);
            default: return (0, travel);
        }
    }

    /// <summary>The page content's pose after a section change: opacity 0.45 -> 1 and 6 units -> 0 to the right.</summary>
    public (float Alpha, float ShiftUnits) SectionPose(double nowMs, UiTokens t)
    {
        var ms = t.Motion(UiMotion.SectionMs);
        var e = t.Ease(UiEase.Standard, (float)(nowMs - _sectionT0), ms);
        return (0.45f + 0.55f * e, t.Motion(UiMotion.SectionTravel) * (1 - e));
    }

    // the opacity at nowMs without ending the transition
    private float Alpha(double nowMs, UiTokens t) => State switch
    {
        Phase.Opening => _from + (1 - _from) * t.Ease(UiEase.Standard, (float)(nowMs - _t0), t.Motion(UiMotion.OpenMs)),
        Phase.Closing => _from * (1 - t.Ease(UiEase.Close, (float)(nowMs - _t0), t.Motion(UiMotion.CloseMs))),
        Phase.Open => 1,
        _ => 0,
    };
}
