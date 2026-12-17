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

/// <summary>One visited place in the Kiln shell's session history (stable across frames and menu opens).</summary>
internal sealed class ShellLocation : IEquatable<ShellLocation>
{
    public ShellSection Section { get; }
    public IReadOnlyList<string> Stack { get; }
    /// <summary>Optional stable page-level selection within the route (e.g. a selected mod on Mods, null elsewhere).</summary>
    public string? Detail { get; }
    /// <summary>For a mod's menu section (<see cref="ShellNav.IsMod"/>), the section's monotonic sequence so a reused
    /// rail slot never resolves to another mod's section; 0 for Kiln's own sections.</summary>
    public long ModSectionSeq { get; }

    public string Route => Stack.Count > 0 ? Stack[^1] : "";

    public ShellLocation(ShellSection section, IReadOnlyList<string>? stack = null, string? detail = null, long modSectionSeq = 0)
    {
        Section = section;
        Stack = stack is { Count: > 0 } s ? [.. s] : [];
        Detail = string.IsNullOrEmpty(detail) ? null : detail;
        ModSectionSeq = ShellNav.IsMod(section) ? modSectionSeq : 0;
    }

    public bool Equals(ShellLocation? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (Section != other.Section || ModSectionSeq != other.ModSectionSeq ||
            !string.Equals(Detail, other.Detail, StringComparison.Ordinal) || Stack.Count != other.Stack.Count)
            return false;
        for (var i = 0; i < Stack.Count; i++)
            if (!string.Equals(Stack[i], other.Stack[i], StringComparison.Ordinal)) return false;
        return true;
    }

    public override bool Equals(object? obj) => obj is ShellLocation other && Equals(other);

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Section);
        h.Add(ModSectionSeq);
        h.Add(Detail, StringComparer.Ordinal);
        foreach (var r in Stack) h.Add(r, StringComparer.Ordinal);
        return h.ToHashCode();
    }
}

/// <summary>The shell's sections, routes, focus memory, reopen state and session navigation history.</summary>
internal sealed class ShellNav
{
    /// <summary>The number of Kiln's own sections (<see cref="ShellSection"/>'s named values).</summary>
    public const int Count = 8;

    /// <summary>The slots for sections mods add (<see cref="ShellSection"/> values <see cref="Count"/> and up): the most the rail
    /// holds at once, every mod together (MenuSections.Total).</summary>
    public const int ModSlots = 16;

    /// <summary>Every section value the model knows: Kiln's own and the mods' slots.</summary>
    public const int Capacity = Count + ModSlots;

    /// <summary>Maximum number of session navigation history entries kept (oldest trimmed once exceeded).</summary>
    public const int HistoryLimit = 64;

    /// <summary>A mod's section (a slot of Ui.AddMenuSection), not one of Kiln's own.</summary>
    public static bool IsMod(ShellSection s) => (int)s is >= Count and < Capacity;

    /// <summary>Frames a remembered focus may wait for its control before the page's default focus is asked instead.</summary>
    internal const int FocusPatience = 3;

    private readonly record struct PendingReopen(ShellLocation Location, int HistoryIndex);

    private readonly List<string>[] _stacks = new List<string>[Capacity];
    private readonly Dictionary<(ShellSection, string), string> _focus = [];
    // the mods' slots are listed only while a mod's section fills them; Commands and Hud only while KilnShell lists them (in a world)
    private uint _listed = ((1u << Count) - 1) & ~(1u << (int)ShellSection.Commands) & ~(1u << (int)ShellSection.Hud);
    private readonly Dictionary<(ShellSection, string), string> _details = [];
    private readonly long[] _modSeq = new long[ModSlots];
    private long _syntheticSeq;
    private readonly List<ShellLocation> _history = [];
    private int _historyIndex = -1;
    private PendingReopen? _pendingUnwind;
    private PendingReopen? _reopenLocation;
    private int _batchDepth;
    private bool _batchTouched;
    private ShellLocation? _batchBefore;
    private string? _profile;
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

    /// <summary>Optional detail selection remembered for the current section and route, or null.</summary>
    public string? Detail => _details.TryGetValue((Section, Route), out var d) ? d : null;

    /// <summary>Snapshot of the current section, route stack, detail selection and mod-section sequence.</summary>
    public ShellLocation CurrentLocation => new(Section, _stacks[(int)Section], Detail, ModSeqOf(Section));

    /// <summary>Number of entries currently held in session navigation history.</summary>
    public int HistoryCount => _history.Count;

    /// <summary>Index of the active entry in session navigation history, or -1 when empty.</summary>
    public int HistoryIndex => _historyIndex;

    /// <summary>Read-only view of session navigation history (tests).</summary>
    internal IReadOnlyList<ShellLocation> History => _history;

    /// <summary>The focus the page is asked for: null nothing, "" its default control, else a control's key.</summary>
    public string? FocusWanted => _focusWant;

    /// <summary>Whether a section is on the rail (Kiln's own are by default, Commands and Hud only once listed: KilnShell lists
    /// them while the game is in a world; a mod's slot while a section fills it).</summary>
    public bool IsListed(ShellSection s) => (int)s is >= 0 and < Capacity && (_listed & (1u << (int)s)) != 0;

    /// <summary>The rail's order, listed or not: Mods, Settings, Keys, Hud, Server, Commands, Conflicts, the mods' sections, Tools.</summary>
    public IReadOnlyList<ShellSection> Order => _order;

    private long ModSeqOf(ShellSection s) => IsMod(s) ? _modSeq[(int)s - Count] : 0;

    /// <summary>The mods' sections on the rail, in their order (<paramref name="inOrder"/>: mod slots only), after Conflicts and
    /// before Tools. A slot in <paramref name="reset"/> holds another section than before (or none): its routes and focus memory
    /// go, and history entries from the previous section sequence become invalid. When the section shown is no longer on the
    /// rail, or another section took its slot, Mods shows (as <see cref="SetListed"/>).</summary>
    public void SetModSections(IReadOnlyList<ShellSection> inOrder, IReadOnlyCollection<ShellSection> reset, IReadOnlyList<long>? seqs = null)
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
        if (seqs is { Count: ModSlots })
        {
            for (var i = 0; i < ModSlots; i++) _modSeq[i] = seqs[i];
        }
        else
        {
            for (var i = 0; i < ModSlots; i++)
            {
                var slot = (ShellSection)(Count + i);
                if (!IsListed(slot)) _modSeq[i] = 0;
                else if (reset.Contains(slot) || _modSeq[i] == 0) _modSeq[i] = ++_syntheticSeq;
            }
        }
        foreach (var s in reset)
        {
            if (!IsMod(s)) continue;
            _stacks[(int)s].Clear();
            foreach (var k in _focus.Keys.Where(k => k.Item1 == s).ToList()) _focus.Remove(k);
            foreach (var k in _details.Keys.Where(k => k.Item1 == s).ToList()) _details.Remove(k);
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

    /// <summary>Isolates navigation session state across profiles: when <paramref name="profile"/> differs from the previously
    /// seen profile key, clears session routes, focus, reopen state and history.</summary>
    public bool CheckProfile(string? profile)
    {
        if (profile is null) return false;
        if (_profile is null)
        {
            _profile = profile;
            return false;
        }
        if (string.Equals(_profile, profile, StringComparison.Ordinal)) return false;
        _profile = profile;
        ResetSession();
        return true;
    }

    /// <summary>Clears all session navigation state (history, reopen target, routes, details and focus memory) while keeping
    /// the current rail listing intact (profile switch or session restart).</summary>
    public void ResetSession()
    {
        foreach (var st in _stacks) st.Clear();
        _focus.Clear();
        _details.Clear();
        _history.Clear();
        _historyIndex = -1;
        _pendingUnwind = null;
        _reopenLocation = null;
        _focusWant = null;
        _focusAge = 0;
        _entry = ShellEntry.None;
        _batchDepth = 0;
        _batchTouched = false;
        _batchBefore = null;
        Section = ShellSection.Mods;
    }

    /// <summary>Groups multi-step programmatic navigation (e.g. Go + PopToRoot + Push) into one atomic history visit.</summary>
    internal readonly struct NavigationBatch : IDisposable
    {
        private readonly ShellNav? _nav;
        internal NavigationBatch(ShellNav nav) => _nav = nav;
        public void Dispose() => _nav?.EndBatch();
    }

    /// <summary>Starts a navigation batch: intermediate route/section changes are applied immediately without adding
    /// intermediate history entries; disposing records one visit for the final location if it changed.</summary>
    public NavigationBatch BatchNavigation()
    {
        if (_batchDepth == 0)
        {
            _batchTouched = false;
            _batchBefore = CurrentLocation;
        }
        _batchDepth++;
        return new NavigationBatch(this);
    }

    private void EndBatch()
    {
        if (_batchDepth <= 0) return;
        _batchDepth--;
        if (_batchDepth != 0) return;
        var touched = _batchTouched;
        var before = _batchBefore;
        _batchTouched = false;
        _batchBefore = null;
        if (!IsOpen) return;
        var after = CurrentLocation;
        if (touched && (before is null || !after.Equals(before)))
        {
            if (_pendingUnwind is not null)
            {
                if (before is not null) CommitLocationIfDiverged(before);
                _pendingUnwind = null;
            }
            _reopenLocation = null;
            RecordVisit(after);
        }
        else if (_history.Count == 0)
        {
            RecordVisit(after);
        }
    }

    /// <summary>Records the current location if history is empty or out of sync with it (e.g. after an explicit open whose
    /// target kept the section's existing route or did not push a route).</summary>
    internal void EnsureHistoryCurrent()
    {
        if (!IsOpen) return;
        _pendingUnwind = null;
        _reopenLocation = null;
        var cur = CurrentLocation;
        if (_history.Count == 0 || _historyIndex < 0 || !_history[_historyIndex].Equals(cur))
            RecordVisit(cur);
    }

    /// <summary>True when <paramref name="loc"/> is currently reachable in this shell: its section is listed, a mod section
    /// still holds the same instance sequence, and any caller validator agrees.</summary>
    public bool IsValidLocation(ShellLocation loc, Func<ShellLocation, bool>? isValid = null)
    {
        if (!IsListed(loc.Section)) return false;
        if (IsMod(loc.Section) && ModSeqOf(loc.Section) != loc.ModSectionSeq) return false;
        return isValid is null || isValid(loc);
    }

    /// <summary>Nearest valid ancestor of <paramref name="loc"/>: <paramref name="loc"/> itself if valid; else drops its
    /// detail; else walks up its route stack to the section's root; else falls back to Mods root.</summary>
    public ShellLocation ResolveValidOrParent(ShellLocation loc, Func<ShellLocation, bool>? isValid = null)
    {
        if (IsValidLocation(loc, isValid)) return loc;
        if (loc.Detail is not null)
        {
            var withoutDetail = new ShellLocation(loc.Section, loc.Stack, null, loc.ModSectionSeq);
            if (IsValidLocation(withoutDetail, isValid)) return withoutDetail;
        }
        if (IsListed(loc.Section) && (!IsMod(loc.Section) || ModSeqOf(loc.Section) == loc.ModSectionSeq))
        {
            for (var len = loc.Stack.Count - 1; len >= 0; len--)
            {
                var parent = new ShellLocation(loc.Section, len == 0 ? [] : loc.Stack.Take(len).ToArray(), null, loc.ModSectionSeq);
                if (IsValidLocation(parent, isValid)) return parent;
            }
        }
        return new ShellLocation(ShellSection.Mods);
    }

    /// <summary>Opens the shell, on <paramref name="section"/> when given (explicit shortcut wins), else restoring the last
    /// meaningful location (including a form unwound by Esc / B on the way out, falling back to the nearest valid parent if
    /// its mod/owner unloaded). Reopening without an explicit destination never adds duplicate history or invalidates Forward.</summary>
    public void Open(ShellSection? section = null, Func<ShellLocation, bool>? isValid = null, bool recordHistory = true)
    {
        IsOpen = true;
        if (section is { } s)
        {
            _pendingUnwind = null;
            _reopenLocation = null;
            if (IsListed(s)) Section = s;
            else if (!IsListed(Section)) Section = ShellSection.Mods;
            var cur = CurrentLocation;
            var valid = ResolveValidOrParent(cur, isValid);
            if (!valid.Equals(cur)) ApplyRawLocation(valid);
            _entry = ShellEntry.Opened;
            AskFocus();
            if (_batchDepth == 0 && recordHistory) RecordVisit(CurrentLocation);
            return;
        }

        _pendingUnwind = null;
        if (_reopenLocation is { } reopen)
        {
            _reopenLocation = null;
            var target = ResolveValidOrParent(reopen.Location, isValid);
            ApplyRawLocation(target);
            if (target.Equals(reopen.Location) &&
                reopen.HistoryIndex >= 0 && reopen.HistoryIndex < _history.Count &&
                _history[reopen.HistoryIndex].Equals(target))
            {
                _historyIndex = reopen.HistoryIndex;
            }
            else if (_historyIndex >= 0 && _historyIndex < _history.Count && _history[_historyIndex].Equals(target))
            {
                // Already pointing at the fallback parent in history: keep index and preserve Forward.
            }
            else if (reopen.HistoryIndex > 0 && reopen.HistoryIndex <= _history.Count && _history[reopen.HistoryIndex - 1].Equals(target))
            {
                _historyIndex = reopen.HistoryIndex - 1;
            }
            else if (reopen.HistoryIndex >= 0 && reopen.HistoryIndex < _history.Count)
            {
                _history[reopen.HistoryIndex] = target;
                _historyIndex = reopen.HistoryIndex;
            }
            else if (_history.Count == 0 && recordHistory)
            {
                RecordVisit(target);
            }
        }
        else
        {
            var cur = CurrentLocation;
            var target = ResolveValidOrParent(cur, isValid);
            if (!target.Equals(cur))
            {
                ApplyRawLocation(target);
                if (_historyIndex > 0 && _history[_historyIndex - 1].Equals(target)) _historyIndex--;
                else if (_historyIndex >= 0 && _historyIndex < _history.Count) _history[_historyIndex] = target;
            }
            if (_history.Count == 0 && recordHistory) RecordVisit(CurrentLocation);
        }
        _entry = ShellEntry.Opened;
        AskFocus();
    }

    /// <summary>Tests: every section back at its root, no focus, reopen state or history remembered.</summary>
    internal void ForgetRoutesForTests()
    {
        _profile = null;
        ResetSession();
    }

    /// <summary>Closes the shell. Sections, routes, focus memory and session history stay for the next open.
    /// <paramref name="fromBack"/> distinguishes closing by unwinding Esc / B from closing directly (menu key, code): when
    /// closing by unwinding, the deepest unwound location is remembered for the next reopen.</summary>
    public void Close(bool fromBack = false)
    {
        if (fromBack)
        {
            if (_pendingUnwind is { } unwound) _reopenLocation = unwound;
            _pendingUnwind = null;
        }
        else
        {
            if (_pendingUnwind is not null)
            {
                var cur = CurrentLocation;
                _pendingUnwind = null;
                CommitLocationIfDiverged(cur);
            }
            _reopenLocation = null;
        }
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
        var before = CurrentLocation;
        Show(section, how);
        if (_batchDepth > 0) _batchTouched = true;
        else if (IsOpen) OnDeliberateNavigation(before);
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
        var before = CurrentLocation;
        _stacks[(int)Section].Add(route);
        _entry = ShellEntry.Pushed;
        AskFocus();
        if (_batchDepth > 0) _batchTouched = true;
        else if (IsOpen) OnDeliberateNavigation(before);
    }

    /// <summary>One level up: false at the root. The parent's remembered focus (the row that opened the child) is asked for.</summary>
    public bool Pop()
    {
        var st = _stacks[(int)Section];
        if (st.Count == 0) return false;
        var before = CurrentLocation;
        st.RemoveAt(st.Count - 1);
        _entry = ShellEntry.Returned;
        AskFocus();
        if (_batchDepth > 0) _batchTouched = true;
        else if (IsOpen) OnDeliberateNavigation(before);
        return true;
    }

    /// <summary>Back to the current section's root route (nothing when already there).</summary>
    public void PopToRoot()
    {
        var st = _stacks[(int)Section];
        if (st.Count == 0) return;
        var before = CurrentLocation;
        st.Clear();
        _entry = ShellEntry.Returned;
        AskFocus();
        if (_batchDepth > 0) _batchTouched = true;
        else if (IsOpen) OnDeliberateNavigation(before);
    }

    /// <summary>Passively stamps the initial detail key onto the current route and history entry when none was recorded yet
    /// (never adds a history entry or invalidates Forward).</summary>
    public void SyncDetail(string? detail)
    {
        if (!IsOpen) return;
        var d = string.IsNullOrEmpty(detail) ? null : detail;
        if (d is null) return;
        _details[(Section, Route)] = d;
        if (_historyIndex >= 0 && _historyIndex < _history.Count)
        {
            var h = _history[_historyIndex];
            if (h.Section == Section && h.Detail is null && SameStack(h.Stack, _stacks[(int)Section]) && h.ModSectionSeq == ModSeqOf(Section))
                _history[_historyIndex] = new ShellLocation(h.Section, h.Stack, d, h.ModSectionSeq);
        }
    }

    /// <summary>Updates the current route and active history entry's detail key in place before leaving the section (e.g.
    /// arrow-selecting a mod in Mods and opening its Settings), so Back returns to that detail.</summary>
    public void AnchorDetail(string? detail)
    {
        if (!IsOpen) return;
        var d = string.IsNullOrEmpty(detail) ? null : detail;
        if (d is null) _details.Remove((Section, Route));
        else _details[(Section, Route)] = d;
        if (_historyIndex >= 0 && _historyIndex < _history.Count)
        {
            var h = _history[_historyIndex];
            if (h.Section == Section && SameStack(h.Stack, _stacks[(int)Section]) && h.ModSectionSeq == ModSeqOf(Section))
                _history[_historyIndex] = new ShellLocation(h.Section, h.Stack, d, h.ModSectionSeq);
        }
    }

    /// <summary>Records an explicit page-level detail visit (e.g. clicking a mod row in Mods). Duplicate visits are ignored.</summary>
    public void VisitDetail(string? detail)
    {
        var before = CurrentLocation;
        var d = string.IsNullOrEmpty(detail) ? null : detail;
        if (d is null) _details.Remove((Section, Route));
        else _details[(Section, Route)] = d;
        if (_batchDepth > 0)
        {
            _batchTouched = true;
            return;
        }
        if (!IsOpen) return;
        var after = CurrentLocation;
        if (after.Equals(before)) return;
        if (_historyIndex >= 0 && _historyIndex < _history.Count && _history[_historyIndex].Equals(after)) return;
        OnDeliberateNavigation(before);
    }

    /// <summary>Whether session history has a reachable entry backward (Mouse4).</summary>
    public bool CanGoBack(Func<ShellLocation, bool>? isValid = null) => FindHistoryStep(-1, isValid).Found;

    /// <summary>Whether session history has a reachable entry forward (Mouse5).</summary>
    public bool CanGoForward(Func<ShellLocation, bool>? isValid = null) => FindHistoryStep(+1, isValid).Found;

    /// <summary>Walks one step backward in session history (Mouse4). Returns false and changes nothing at the start of history.</summary>
    public bool HistoryBack(Func<ShellLocation, bool>? isValid = null) => StepHistory(-1, isValid);

    /// <summary>Walks one step forward in session history (Mouse5). Returns false and changes nothing at the end of history.</summary>
    public bool HistoryForward(Func<ShellLocation, bool>? isValid = null) => StepHistory(+1, isValid);

    private readonly record struct HistoryStep(bool Found, int Index, ShellLocation? Target, bool ReplaceEntry);

    private HistoryStep FindHistoryStep(int delta, Func<ShellLocation, bool>? isValid)
    {
        if (!IsOpen || _history.Count == 0 || delta == 0) return default;
        var current = CurrentLocation;
        if (delta > 0 && _pendingUnwind is { } unwound &&
            unwound.HistoryIndex >= 0 && unwound.HistoryIndex < _history.Count &&
            _historyIndex == unwound.HistoryIndex && !current.Equals(_history[_historyIndex]))
        {
            var origin = _history[_historyIndex];
            if (IsValidLocation(origin, isValid) && !origin.Equals(current))
                return new HistoryStep(true, _historyIndex, origin, false);
        }
        HistoryStep fallback = default;
        for (var i = _historyIndex + delta; i >= 0 && i < _history.Count; i += delta)
        {
            var candidate = _history[i];
            if (IsValidLocation(candidate, isValid))
            {
                if (candidate.Equals(current)) continue;
                return new HistoryStep(true, i, candidate, false);
            }
            if (!fallback.Found)
            {
                var parent = ResolveValidOrParent(candidate, isValid);
                if (!parent.Equals(current)) fallback = new HistoryStep(true, i, parent, true);
            }
        }
        return fallback;
    }

    private bool StepHistory(int delta, Func<ShellLocation, bool>? isValid)
    {
        var step = FindHistoryStep(delta, isValid);
        if (!step.Found || step.Target is not { } target) return false;
        var prevSection = Section;
        var prevDepth = Depth;
        if (step.ReplaceEntry) _history[step.Index] = target;
        _pendingUnwind = null;
        _reopenLocation = null;
        ApplyRawLocation(target);
        _historyIndex = step.Index;
        _entry = target.Section != prevSection ? ShellEntry.Switched
            : Depth < prevDepth ? ShellEntry.Returned
            : Depth > prevDepth ? ShellEntry.Pushed
            : ShellEntry.Switched;
        AskFocus();
        return true;
    }

    private void OnDeliberateNavigation(ShellLocation before)
    {
        var after = CurrentLocation;
        if (_pendingUnwind is not null)
        {
            CommitLocationIfDiverged(before);
            _pendingUnwind = null;
        }
        _reopenLocation = null;
        RecordVisit(after);
    }

    private void CommitLocationIfDiverged(ShellLocation loc)
    {
        if (_history.Count == 0 || _historyIndex < 0 || !_history[_historyIndex].Equals(loc))
            RecordVisit(loc);
    }

    private void RecordVisit(ShellLocation loc)
    {
        if (_historyIndex >= 0 && _historyIndex < _history.Count && _history[_historyIndex].Equals(loc))
            return;  // ignore duplicate visit
        if (_historyIndex + 1 < _history.Count)
            _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
        _history.Add(loc);
        if (_history.Count > HistoryLimit)
        {
            _history.RemoveAt(0);
            if (_pendingUnwind is { } u) _pendingUnwind = u.HistoryIndex > 0 ? u with { HistoryIndex = u.HistoryIndex - 1 } : null;
            if (_reopenLocation is { } r) _reopenLocation = r.HistoryIndex > 0 ? r with { HistoryIndex = r.HistoryIndex - 1 } : null;
        }
        _historyIndex = _history.Count - 1;
    }

    private void ApplyRawLocation(ShellLocation loc)
    {
        Section = loc.Section;
        var st = _stacks[(int)loc.Section];
        st.Clear();
        foreach (var r in loc.Stack) st.Add(r);
        var route = loc.Route;
        if (loc.Detail is { Length: > 0 } d) _details[(loc.Section, route)] = d;
        else _details.Remove((loc.Section, route));
    }

    private static bool SameStack(IReadOnlyList<string> a, List<string> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        return true;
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
    /// caller closes the shell (motion, sound, <see cref="Close"/> with <c>fromBack: true</c>).</summary>
    public ShellBackStep Back(bool modalTookIt, bool pageTookIt)
    {
        if (!IsOpen) return ShellBackStep.None;
        if (modalTookIt) return ShellBackStep.Modal;
        if (pageTookIt) return ShellBackStep.Page;
        var st = _stacks[(int)Section];
        if (st.Count > 0)
        {
            var before = CurrentLocation;
            var beforeIndex = _historyIndex;
            st.RemoveAt(st.Count - 1);
            _entry = ShellEntry.Returned;
            AskFocus();
            _pendingUnwind ??= new PendingReopen(before, beforeIndex);
            if (_historyIndex > 0 && _history[_historyIndex - 1].Equals(CurrentLocation))
                _historyIndex--;
            return ShellBackStep.Popped;
        }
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
