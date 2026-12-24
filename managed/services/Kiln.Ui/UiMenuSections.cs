// SPDX-License-Identifier: MIT
// A mod's own sections in the Kiln menu's rail (0.2.0-dev.32.3; Jace's EMBER report #14a, the owner's decision of 2026-11-30:
// a "Mods" caption between Conflicts and Developer, at most two sections per mod). Ui.AddMenuSection puts a row with the
// mod's icon and title under that caption; choosing it (the rail, LB / RB, Q / E, Ui.OpenMenuSection) shows the mod's page in
// the work area, inside the same shell as Kiln's own pages: the header, the hint bar, Back, the motion, the sounds and each
// section's focus memory are the shell's (KilnShell.cs, ShellNav.cs). The mod draws with UiDraw like in a window.
//
// MenuSections keeps what the mods added (any thread); KilnShell.SyncMenuSections hands it to the rail on the render thread
// (ShellNav.SetModSections; the shell keeps only each slot's section number, never a page, so nothing of a removed section or
// an unloaded mod stays referenced while the menu draws no frames); ModMenuPage is the IKilnPage that calls the mod
// (UiWindowChrome.InvokeModPage, as the mod's code). A Draw that throws removes its section for the session (logged once);
// another callback that throws is not asked again (logged once). The mod unloading, or Dispose, removes the section: the shell
// shows Mods when it was shown.
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

#pragma warning disable KILNX033 // this file defines the experimental surface

namespace Kiln;

/// <summary>
/// A section a mod adds to the Kiln menu's rail (<see cref="Ui.AddMenuSection"/>): a row with your icon and
/// <see cref="Title"/> under the rail's "Mods" caption, and your page in the work area when it is chosen. Every member is read
/// once, when the section is added: add it again to change it. Callbacks run on the render thread as your mod's code (an
/// <c>await</c> continues on your mod's scheduler); keep them cheap and do world changes on the tick thread.
/// </summary>
/// <example><code>
/// Ui.AddMenuSection("lantern-keeper", new UiMenuSection
/// {
///     Title = "Lanterns",
///     Draw = (ui, page) => ui.Text($"{Lit} lanterns lit"),
/// });
/// </code></example>
public sealed class UiMenuSection
{
    /// <summary>Tells your sections apart (<see cref="Ui.OpenMenuSection"/>); never shown to the player. Null or blank:
    /// <c>"main"</c>. Each section of a mod needs its own.</summary>
    public string? Id { get; init; }

    /// <summary>The row's words on the rail, in the player's language (a word or two: the rail is narrow and a longer title
    /// is cut with "…"). Required.</summary>
    public string Title { get; init; } = "";

    /// <summary>The picture on the rail row; null: your mod's icon (<see cref="ModIcons.Of"/>).</summary>
    public ModIcon? Icon { get; init; }

    /// <summary>Where the row goes among the mods' sections: lower first; the same order in the order they were added.</summary>
    public int Order { get; init; }

    /// <summary>True (the default): Kiln draws the page's surface (the panel of Kiln's own pages) and gives your drawing its
    /// padding and a scrolling region. False: your page draws the whole work area itself (columns of its own,
    /// <see cref="UiDraw.BeginGamePanel"/>), still inside a scrolling region.</summary>
    public bool Panel { get; init; } = true;

    /// <summary>Draws your page, every frame it is shown. The cursor starts at the page's top left; draw with
    /// <see cref="UiDraw"/> as in a window. <see cref="UiMenuPageContext"/> is the page's place in the shell (its area, routes,
    /// focus, keys). Required. One that throws removes the section for this session (your mod's log has the exception).</summary>
    public Action<UiDraw, UiMenuPageContext>? Draw { get; init; }

    /// <summary>B / Esc / the Back hint, asked before the shell's own steps: answer true when the press closed something of
    /// your page's that is open (its own pop-up or question, a detail view drawn in place of the list). Never for where the
    /// focus is: Back never just moves the focus, so with nothing open the first press closes the menu. False lets the shell
    /// pop your route (<see cref="UiMenuPageContext.Push"/>), else close the menu. Null: always false.</summary>
    public Func<UiMenuPageContext, bool>? Back { get; init; }

    /// <summary>Your page's hints for the hint bar this frame, left to right (Search, a page action ...). The shell adds
    /// Sections before them and Choose and Back after them; a hint for Confirm or Back replaces the shell's words for it.
    /// Previous and Next are the shell's section keys and are left out. Null: none.</summary>
    public Func<IReadOnlyList<UiHint>>? Hints { get; init; }

    /// <summary>A small number at the rail row's end (things waiting for the player), 0 for none. Asked every frame the menu
    /// shows. Null: none.</summary>
    public Func<int>? Badge { get; init; }

    /// <summary>Shows a place in your page that <see cref="Ui.OpenMenuSection"/> named (its <c>target</c>): push a route, select
    /// a row. Answer false when your page does not know it (it still shows, as it was). Null: targets are ignored.</summary>
    public Func<string, bool>? Open { get; init; }

    /// <summary>Your page stopped being shown: another section, the menu closed, or the section was removed. Apply what it
    /// holds (a value being typed) and hurry its saves: nothing waits for the next visit. Null: nothing.</summary>
    public Action? Hidden { get; init; }
}

/// <summary>
/// What your page knows about the Kiln menu and tells it, this frame (<see cref="UiMenuSection.Draw"/>,
/// <see cref="UiMenuSection.Back"/>). One instance per section, valid inside its callbacks; its requests act only on the
/// render thread, while the section is the one shown and has not been removed (one from an <c>await</c>'s continuation on
/// your mod's scheduler, or from a section you disposed, does nothing).
/// </summary>
public sealed class UiMenuPageContext
{
    private readonly MenuSections.Entry? _entry;
    private ShellPageContext? _shell;
    private ShellSection _slot;
    private int _thread;  // the render thread, where the shell bound it

    internal UiMenuPageContext(string modId, string sectionId, MenuSections.Entry? entry = null)
    {
        ModId = modId;
        SectionId = sectionId;
        _entry = entry;
    }

    internal void Bind(ShellPageContext shell, ShellSection slot, UiRect content)
    {
        Bind(shell, slot);
        Content = content;
    }

    internal void Bind(ShellPageContext shell, ShellSection slot)
    {
        _shell = shell;
        _slot = slot;
        _thread = Environment.CurrentManagedThreadId;
    }

    // the shell's context while this section is the one shown, on the render thread, else null: a request from another
    // thread (the shell's routes and focus memory are the render thread's), from a removed section (whose slot another
    // section may hold now) or while another section shows does nothing
    private ShellPageContext? Live =>
        _shell is { } c && c.Section == _slot && _entry is not { Removed: true } && Environment.CurrentManagedThreadId == _thread ? c : null;

    /// <summary>The mod the section belongs to (the id given to <see cref="Ui.AddMenuSection"/>).</summary>
    public string ModId { get; }

    /// <summary>The section's <see cref="UiMenuSection.Id"/> (<c>"main"</c> when none was given).</summary>
    public string SectionId { get; }

    /// <summary>The area your page draws in, in screen pixels: the work area right of the rail, inside the panel's padding
    /// when <see cref="UiMenuSection.Panel"/> is on. It carries the section change's motion (a few units of offset).</summary>
    public UiRect Content { get; private set; }

    /// <summary>Pixels per UI unit (the game's pixels per unit times the player's Kiln size).</summary>
    public float Scale => _shell?.Scale ?? 1;

    /// <summary><paramref name="units"/> UI units in pixels.</summary>
    public float U(float units) => units * Scale;

    /// <summary>Your page's route: "" at its root, else what it pushed last (<see cref="Push"/>). Kept while the player visits
    /// other sections and while the menu is closed.</summary>
    public string Route => _shell is { } c ? c.Nav.RouteOf(_slot) : "";

    /// <summary>Goes one level deeper in your page (a detail view); Back pops it.</summary>
    public void Push(string route)
    {
        ArgumentNullException.ThrowIfNull(route);
        Live?.Push(route);
    }

    /// <summary>Back to your page's root route.</summary>
    public void PopToRoot() => Live?.PopToRoot();

    /// <summary>Closes the Kiln menu (after this frame): a row that opens a window of your own.</summary>
    public void Close() => Live?.Close();

    /// <summary>A text field or a key capture of your page has the keyboard this frame: the shell leaves Q / E, LB / RB and
    /// Back to it. Call it every frame it holds.</summary>
    public void HoldKeys() => Live?.HoldKeys();

    /// <summary>The player used a controller last (draw its glyphs, a larger focus).</summary>
    public bool Gamepad => _shell?.Device == ShellDevice.Gamepad;

    /// <summary>Keyboard or controller navigation is in use: focused rows draw their focus fill.</summary>
    public bool NavVisible => _shell?.NavVisible ?? false;

    /// <summary>A confirmation of Kiln is up over your page this frame and has the input: act on no key or button you read
    /// yourself.</summary>
    public bool ModalUp => _shell?.ModalUp ?? false;

    /// <summary>True on the first frame the section shows after the menu opened on it, the player switched to it, or
    /// <see cref="Ui.OpenMenuSection"/> asked for it.</summary>
    public bool FirstShown => _shell?.Entry is ShellEntry.Opened or ShellEntry.Switched or ShellEntry.Requested;

    /// <summary>True once when the shell wants the control <paramref name="key"/> focused (the one your page reported with
    /// <see cref="Focused"/> before the player left): focus it this frame.</summary>
    public bool WantsFocus(string key) => Live?.WantsFocus(key) ?? false;

    /// <summary>True once when the shell wants your page's default control focused (nothing remembered, or that control is
    /// gone).</summary>
    public bool WantsDefaultFocus() => Live?.WantsDefaultFocus() ?? false;

    /// <summary>Tells the shell that the control <paramref name="key"/> has the focus: remembered for this section and route,
    /// asked for again when the player comes back.</summary>
    public void Focused(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Live?.Focused(key);
    }
}

/// <summary>
/// The answer of <see cref="Ui.AddMenuSection"/>: Dispose removes the section. A section the Kiln menu refused (a mod's third
/// section, one Id twice, a full rail) is not shown: <see cref="Added"/> is false and <see cref="RefusedReason"/> says why
/// (kiln.log has the same line).
/// </summary>
public sealed class UiMenuSectionHandle : IDisposable
{
    private readonly Action? _dispose;
    private int _done;

    internal UiMenuSectionHandle(Action? dispose, string? refused)
    {
        _dispose = dispose;
        RefusedReason = refused;
    }

    /// <summary>True when the section was added (it shows until Dispose or your mod unloads).</summary>
    public bool Added => RefusedReason is null;

    /// <summary>Why the section was not added, in a sentence; null when it was.</summary>
    public string? RefusedReason { get; }

    /// <summary>Removes the section (nothing when it was refused or is already gone). Any thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _done, 1) == 0) _dispose?.Invoke();
    }
}

public static unsafe partial class Ui
{
    /// <summary>
    /// Adds a section of <paramref name="modId"/> to the Kiln menu's rail, under its "Mods" caption between Conflicts and
    /// Developer: a row with the section's icon and title, and your page in the work area when the player chooses it (the
    /// rail, LB / RB, Q / E, <see cref="OpenMenuSection"/>). A mod may add up to two sections; a third, a second with the same
    /// <see cref="UiMenuSection.Id"/>, or one more than the rail holds is refused: the handle says why
    /// (<see cref="UiMenuSectionHandle.RefusedReason"/>) and so does kiln.log. Owned by the calling mod (off the tick thread:
    /// the mod whose code the callbacks are): Dispose removes the section, and so does the mod unloading. Any thread. Shown in
    /// the Kiln menu of kiln.ui with the redesign's layout (0.2.0-dev.32.2 and later); an older menu has no rail. A late call
    /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) is refused:
    /// <see cref="UiMenuSectionHandle.RefusedReason"/> says the mod has unloaded (since 1.0).
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="modId"/> or <see cref="UiMenuSection.Title"/> is blank, or
    /// <see cref="UiMenuSection.Draw"/> is null.</exception>
    /// <example><code>
    /// var lanterns = Ui.AddMenuSection("lantern-keeper", new UiMenuSection
    /// {
    ///     Title = "Lanterns",
    ///     Draw = (ui, page) =>
    ///     {
    ///         ui.Text($"{Lit} lanterns lit");
    ///         if (ui.ActionButton("Relight all", UiButtonKind.Primary)) Scheduler.Post(RelightAll);
    ///     },
    ///     Badge = () => Unlit,
    /// });
    /// if (!lanterns.Added) Log.Warn(lanterns.RefusedReason!);
    /// </code></example>
    [ClientOnly]
    public static UiMenuSectionHandle AddMenuSection(string modId, UiMenuSection section)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentNullException.ThrowIfNull(section);
        // a late call (the calling mod, or the mod whose code the callbacks are, has unloaded): refused, never Kiln's own
        // no mod on the thread: the callbacks' mod, then the mod whose thread it is
        if (!UiModCalls.TryThreadsMod("Ui.AddMenuSection", out var owner)) return new UiMenuSectionHandle(null, UiModCalls.Unloaded);
        owner ??= MenuSections.OwnerOf(section);
        if (owner is null && !UiModCalls.TryCaller("Ui.AddMenuSection", out owner)) return new UiMenuSectionHandle(null, UiModCalls.Unloaded);
        if (UiModCalls.Late("Ui.AddMenuSection", owner)) return new UiMenuSectionHandle(null, UiModCalls.Unloaded);
        return MenuSections.Add(modId, section, owner);
    }

    /// <summary>
    /// Opens the Kiln menu on a section of <paramref name="modId"/> (<see cref="AddMenuSection"/>): the one with
    /// <paramref name="sectionId"/>, or with none the mod's first on the rail; <paramref name="target"/> goes to its page's
    /// <see cref="UiMenuSection.Open"/>. False when the mod has no such section (nothing opens). Any thread.
    /// </summary>
    /// <example><c>Ui.OpenMenuSection("lantern-keeper", target: "lantern:12")</c></example>
    [ClientOnly]
    public static bool OpenMenuSection(string modId, string? sectionId = null, string? target = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        if (MenuSections.Find(modId, sectionId) is null) return false;
        KilnShell.RequestModSection(modId, sectionId, target);  // found again on the render thread: the slot may change before
        return true;
    }

    /// <summary>
    /// Opens the Kiln menu on its Settings section: with no <paramref name="modId"/> (or a blank one) on the directory of
    /// owners, with one on that mod's settings form (the directory's row focused, as the Mods page's Settings button does).
    /// False when Kiln's overlay is unavailable (such as on a dedicated server or with overlay drawing off) or the mod has
    /// nothing in Settings (a typed config, a page of its own, an action row, an EMF setting), and nothing opens. Any thread.
    /// </summary>
    /// <example><c>Ui.OpenSettings("lantern-keeper")</c></example>
    [ClientOnly, AnyThread]
    public static bool OpenSettings(string? modId = null)
    {
        if (!UiNative.Available || UiNative.DrawingOffReason is not null || ModsBackend.Current?.Side == ModSide.Server || KilnShell.Disabled)
            return false;
        if (string.IsNullOrWhiteSpace(modId))
        {
            UiEngine.EnsureStarted();
            KilnShell.Request(ShellSection.Settings, PageSettings.DirectoryTarget);  // the directory of owners
            return true;
        }
        if (SettingsOwners.ModOwnerId(modId) is not { } ownerId) return false;
        UiEngine.EnsureStarted();
        KilnShell.Request(ShellSection.Settings, "owner:" + ownerId);  // the owner is checked again on the render thread: the mod may unload before
        return true;
    }

    /// <summary>
    /// Opens the Kiln menu on its Server section with the offered server window identified by <paramref name="modId"/> and
    /// <paramref name="windowId"/> chosen (selected in the offered list; the player still presses Open to open it, and the
    /// player's server-window switches still govern what may show). Returns <see langword="false"/> without opening the
    /// menu when Kiln's overlay is unavailable (such as on a dedicated server or with overlay drawing off), server windows
    /// are blocked by the player's switches or connection state, or the server is not currently offering that window.
    /// Any thread. Since 1.0.
    /// </summary>
    /// <param name="modId">The id of the server mod that registered the window.</param>
    /// <param name="windowId">The window's id within that mod.</param>
    /// <exception cref="ArgumentException"><paramref name="modId"/> or <paramref name="windowId"/> is null or blank.</exception>
    /// <example><c>Ui.OpenServerWindow("my-mod", "setup")</c></example>
    [ClientOnly, AnyThread]
    public static bool OpenServerWindow(string modId, string windowId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        if (!UiNative.Available || UiNative.DrawingOffReason is not null || ModsBackend.Current?.Side == ModSide.Server || KilnShell.Disabled)
            return false;
        if (modId.Contains('/') || windowId.Contains('/')) return false;
        if (ServerSection.State?.Invoke() is not { Blocked: null } state || state.Windows is null) return false;
        var key = modId + "/" + windowId;
        var offered = false;
        foreach (var w in state.Windows)
            if (string.Equals(w.Key, key, StringComparison.Ordinal)) { offered = true; break; }
        if (!offered) return false;
        UiEngine.EnsureStarted();
        KilnShell.Request(ShellSection.Server, "window:" + key);
        return true;
    }

    /// <summary>
    /// The server window currently chosen on the Kiln menu's Server page as <c>(ModId, WindowId)</c> (what
    /// <see cref="OpenServerWindow"/> chose, or what the Server page has selected), or <see langword="null"/> when no
    /// offered window is chosen, Kiln's overlay is unavailable, or server windows are blocked or no longer offer it.
    /// Any thread. Since 1.0.
    /// </summary>
    [ClientOnly, AnyThread]
    public static (string ModId, string WindowId)? SelectedServerWindow
    {
        get
        {
            if (!UiNative.Available || UiNative.DrawingOffReason is not null || ModsBackend.Current?.Side == ModSide.Server || KilnShell.Disabled)
                return null;
            if (KilnShell.ServerWindowChoice() is not { Length: > 0 } key) return null;
            if (ServerSection.State?.Invoke() is not { Blocked: null } state || state.Windows is null) return null;
            var offered = false;
            foreach (var w in state.Windows)
                if (string.Equals(w.Key, key, StringComparison.Ordinal)) { offered = true; break; }
            if (!offered) return null;
            var slash = key.IndexOf('/');
            if (slash <= 0 || slash >= key.Length - 1 || key.IndexOf('/', slash + 1) >= 0) return null;
            return (key[..slash], key[(slash + 1)..]);
        }
    }
}

/// <summary>The sections mods added (Ui.AddMenuSection). Any thread, but for the calls into the mods (the render thread).</summary>
internal static class MenuSections
{
    /// <summary>The most sections one mod may add (the owner's decision, 2026-11-30).</summary>
    internal const int PerMod = 2;

    /// <summary>The most sections of mods the rail holds, every mod together.</summary>
    internal const int Total = ShellNav.ModSlots;

    /// <summary>The id of a section added without one.</summary>
    internal const string DefaultId = "main";

    // a Draw slower than this, or another callback (asked every frame) slower than EverySlowMs, is logged once
    internal const double DrawSlowMs = 8, EverySlowMs = 4;

    /// <summary>One section: what the mod gave, read once.</summary>
    internal sealed class Entry
    {
        internal Entry(string modId, string id, UiMenuSection s, ModContext? owner, long seq, ShellSection slot)
        {
            ModId = modId;
            Id = id;
            Title = OneLine(s.Title);
            Icon = s.Icon;
            Order = s.Order;
            Panel = s.Panel;
            Draw = s.Draw!;
            Back = s.Back;
            Hints = s.Hints;
            Badge = s.Badge;
            Open = s.Open;
            Hidden = s.Hidden;
            Owner = owner;
            Seq = seq;
            Slot = slot;
            RailId = "##kiln.shell.mod." + seq.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ChildId = "kiln.shell.modpage." + seq.ToString(System.Globalization.CultureInfo.InvariantCulture);
            What = $"Kiln menu section '{Title}' of {modId}";
            Context = new UiMenuPageContext(modId, id, this);
            Page = new ModMenuPage(this);
            DrawCall = ui =>
            {
                try { Draw(ui, Context); }
                catch (Exception e) { DrawFailed = e; }
            };
        }

        public string ModId { get; }
        public string Id { get; }
        public string Title { get; }
        public ModIcon? Icon { get; }
        public int Order { get; }
        public bool Panel { get; }
        public Action<UiDraw, UiMenuPageContext> Draw { get; }
        public Func<UiMenuPageContext, bool>? Back { get; }
        public Func<IReadOnlyList<UiHint>>? Hints { get; }
        public Func<int>? Badge { get; }
        public Func<string, bool>? Open { get; }
        public Action? Hidden { get; }
        public ModContext? Owner { get; }
        public long Seq { get; }
        public ShellSection Slot { get; }
        public string RailId { get; }
        public string ChildId { get; }
        public string What { get; }
        public UiMenuPageContext Context { get; }
        public ModMenuPage Page { get; }
        internal Action<UiDraw> DrawCall { get; }
        internal UiMenuSectionHandle Handle { get; set; } = null!;
        internal volatile bool Removed;

        // render thread: what Draw threw this frame; the callbacks that threw (never asked again), logged as slow (once each)
        internal Exception? DrawFailed;
        internal readonly HashSet<Delegate> Faulted = new(ReferenceEqualityComparer.Instance);
        internal readonly HashSet<Delegate> Slow = new(ReferenceEqualityComparer.Instance);

        // render thread: the title as the rail shows it at a width (cut with "…" when longer)
        internal (float Width, string Shown) Fit = (-1, "");
        internal ModIcon? Picture;
        internal bool PictureAsked;
    }

    private static readonly object Lock = new();
    private static Entry[] _entries = [];  // in rail order: Order, then the order added
    private static long _seq, _version;

    /// <summary>A change counter: the shell hands the sections to the rail again when it moved.</summary>
    internal static long Version => Interlocked.Read(ref _version);

    /// <summary>Every section, in rail order.</summary>
    internal static IReadOnlyList<Entry> All
    {
        get
        {
            lock (Lock) return _entries;
        }
    }

    /// <summary>The sections and the change counter they belong to, read together.</summary>
    internal static (long Version, Entry[] Entries) Snapshot()
    {
        lock (Lock) return (_version, _entries);
    }

    /// <summary>A mod's sections, in rail order.</summary>
    internal static IReadOnlyList<Entry> Of(string modId)
    {
        lock (Lock) return _entries.Where(e => e.ModId == modId).ToArray();
    }

    internal static UiMenuSectionHandle Add(string modId, UiMenuSection section, ModContext? owner)
    {
        var title = section.Title;
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Title is blank: the rail shows it", nameof(section));
        if (section.Draw is null) throw new ArgumentException("Draw is null: the section has nothing to show", nameof(section));
        var id = string.IsNullOrWhiteSpace(section.Id) ? DefaultId : section.Id.Trim();
        string? refused = null;
        Entry? entry = null;
        Action? retired = null;
        lock (Lock)
        {
            UiModCalls.RequireAlive(owner);
            var mine = _entries.Count(e => e.ModId == modId);
            if (_entries.Any(e => e.ModId == modId && e.Id == id))
                refused = $"{modId} already has a section with the id '{id}' in the Kiln menu: '{title.Trim()}' was not added " +
                          "(give each section its own Id, or dispose the first one)";
            else if (mine >= PerMod)
                refused = $"{modId} already has {PerMod} sections in the Kiln menu, the most one mod may add: '{title.Trim()}' was not " +
                          "added (dispose one of them first, or put this page inside one of them)";
            else if (FreeSlot() is not { } slot)
                refused = $"the Kiln menu's rail already holds {Total} sections of mods: '{title.Trim()}' of {modId} was not added";
            else
            {
                var e = new Entry(modId, id, section, owner, ++_seq, slot);
                Action unload = () => Remove(x => ReferenceEquals(x, e));
                entry = e;
                retired = unload;
                // Dispose also takes the section's unload step off its mod: a mod that adds its section anew to change it
                // (every member is read once) does not grow its Retiring list for the session
                e.Handle = new UiMenuSectionHandle(() =>
                {
                    Remove(x => ReferenceEquals(x, e));
                    if (owner is not null) owner.Retiring -= unload;
                }, null);
                _entries = [.. _entries.Append(e).OrderBy(x => x.Order).ThenBy(x => x.Seq)];
                Interlocked.Increment(ref _version);
            }
        }
        if (refused is not null)
        {
            if (owner is not null) owner.Log.Warn(refused);
            else UiEngine.Log(LogLevel.Warn, refused);
            return new UiMenuSectionHandle(null, refused);
        }
        if (owner is not null)
        {
            if (!owner.TryOnRetiring(retired!)) retired!();  // its unload ran between RequireAlive and here
            else if (entry!.Removed) owner.Retiring -= retired;  // gone meanwhile (Dispose, a Draw that threw): nothing left to do
        }
        return entry!.Handle;
    }

    // The lowest slot no section holds (lock held), or null when the rail is full.
    private static ShellSection? FreeSlot()
    {
        for (var i = ShellNav.Count; i < ShellNav.Capacity; i++)
        {
            var s = (ShellSection)i;
            if (!_entries.Any(e => e.Slot == s)) return s;
        }
        return null;
    }

    private static void Remove(Func<Entry, bool> which)
    {
        lock (Lock)
        {
            var gone = _entries.Where(which).ToArray();
            if (gone.Length == 0) return;
            foreach (var e in gone) e.Removed = true;
            _entries = _entries.Where(e => !e.Removed).ToArray();
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>The mod whose code the section's callbacks are (the owner of a section added off the tick thread, where the
    /// caller is not known); null when none is a mod's.</summary>
    internal static ModContext? OwnerOf(UiMenuSection s)
    {
        Delegate?[] all = [s.Draw, s.Back, s.Hints, s.Badge, s.Open, s.Hidden];
        foreach (var d in all)
            if (d is not null && ModContext.OwnerOf(d) is { } m) return m;
        return null;
    }

    /// <summary>The slot of a mod's section (<paramref name="sectionId"/>, or with none or a blank one the mod's first on the
    /// rail), or null.</summary>
    internal static ShellSection? Find(string modId, string? sectionId)
    {
        var id = string.IsNullOrWhiteSpace(sectionId) ? null : sectionId.Trim();
        lock (Lock)
        {
            foreach (var e in _entries)
                if (e.ModId == modId && (id is null || e.Id == id)) return e.Slot;
        }
        return null;
    }

    /// <summary>The page of the section <paramref name="seq"/> (Entry.Seq) while it is still added, else null. Any thread: the
    /// shell keeps only the numbers of the sections it shows, never their pages, so a removed section (and an unloaded mod's
    /// code) is let go at once, also while the Kiln menu draws no frames.</summary>
    internal static ModMenuPage? PageOf(long seq)
    {
        if (seq == 0) return null;
        foreach (var e in Volatile.Read(ref _entries))
            if (e.Seq == seq) return e.Removed ? null : e.Page;
        return null;
    }

    // A title on one line: runs of white space (a line break, a tab) as one space.
    private static string OneLine(string title) =>
        string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>The section's picture: its own icon, else its mod's (read once, off the rail's per-frame path after that).</summary>
    internal static ModIcon? PictureOf(Entry e)
    {
        if (e.PictureAsked) return e.Picture;
        e.PictureAsked = true;
        try { e.Picture = e.Icon ?? ModIcons.Of(e.ModId); }
        catch (Exception x) { UiEngine.Log(LogLevel.Debug, $"{e.What}: no icon ({x.Message})"); }
        return e.Picture;
    }

    /// <summary>One call into a section's mod, as the mod (UiModCalls.Invoke), caught here: a callback that throws is logged
    /// once and not asked again; one slower than <paramref name="slowMs"/> is logged once (it runs on the render thread). False
    /// when it threw, was not asked (it threw before, the section is gone, the mod is unloading).</summary>
    internal static bool Call(Entry e, Delegate callback, Action<Delegate> invoke, string what, double slowMs = EverySlowMs,
        bool evenRemoved = false)
    {
        if ((e.Removed && !evenRemoved) || e.Faulted.Contains(callback)) return false;
        Exception? failed = null;
        var t0 = Stopwatch.GetTimestamp();
        var ran = UiModCalls.Invoke(e.Owner, d =>
        {
            try { invoke(d); }
            catch (Exception x) { failed = x; }
        }, callback, $"{e.What}: {what}", requireRun: true);
        var ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (failed is not null)
        {
            e.Faulted.Add(callback);
            Say(e, LogLevel.Error, $"{e.What}: {what} threw and is not asked again this session: {failed}");
            return false;
        }
        if (ran && ms > slowMs && e.Slow.Add(callback))
            Say(e, LogLevel.Warn, $"{e.What}: {what} took {ms:0} ms on the render thread (the frame waits for it): do slow work on the tick thread or in a task");
        return ran;
    }

    /// <summary>The section's Draw threw (or Kiln's own code around it did): the section goes for this session, logged once.</summary>
    internal static void Fault(Entry e, string what, Exception x)
    {
        if (e.Removed) return;
        Say(e, LogLevel.Error, $"{e.What} threw in {what} and is removed from the Kiln menu for this session: {x}");
        e.Handle.Dispose();
    }

    // A line in the mod's log (kiln.log, tagged with the mod), or Kiln's own when the section is no mod's.
    internal static void Say(Entry e, LogLevel level, string text)
    {
        if (e.Owner is { } m) m.Log.Write(level, text);
        else UiEngine.Log(level, text);
    }

    internal static void ResetForTests()
    {
        lock (Lock)
        {
            foreach (var e in _entries) e.Removed = true;
            _entries = [];
            Interlocked.Increment(ref _version);
        }
    }
}

/// <summary>A mod's section as a page of the shell (MenuSections.Entry): the panel, the scrolling region, the calls into the
/// mod. Render thread.</summary>
internal sealed class ModMenuPage(MenuSections.Entry entry) : IKilnPage
{
    internal MenuSections.Entry Entry => entry;

    public ShellSection Section => entry.Slot;

    public int Badge
    {
        get
        {
            if (entry.Badge is not { } f) return 0;
            var n = 0;
            return MenuSections.Call(entry, f, d => n = ((Func<int>)d)(), "Badge") ? Math.Max(0, n) : 0;
        }
    }

    public void Draw(UiDraw ui, ShellPageContext ctx)
    {
        if (entry.Removed) return;
        if (ctx.Entry == ShellEntry.Reselected && ctx.Nav.Depth > 0) ctx.PopToRoot();  // chosen again on the rail: its root
        if (UiEngine.WaitsForKey) ctx.HoldKeys();  // a "press a key" box of Kiln's in the page
        var t = KilnShell.TokensNow;
        var r = ctx.Content;
        var s = ctx.Scale;
        var pad = 0f;
        if (entry.Panel)
        {
            ui.DrawRect(UiLayer.Window, r.X, r.Y, r.Right, r.Bottom, t[UiToken.Panel]);
            ui.DrawRect(UiLayer.Window, r.X, r.Y, r.Right, r.Bottom, t[UiToken.Edge], 0, 1 * s);
            pad = t.Metric(UiMetric.PanelPadding) * s;
        }
        entry.Context.Bind(ctx, entry.Slot, new UiRect(r.X + pad, r.Y + pad, Math.Max(0, r.Width - 2 * pad), Math.Max(0, r.Height - 2 * pad)));
        var c = ui.Cursor;
        ui.SetCursor(r.X - c.WindowX, r.Y - c.WindowY + c.ScrollY);
        var t0 = Stopwatch.GetTimestamp();
        var ran = false;
        using (ui.PushColor(UiColorSlot.ChildBg, Color.Black.WithAlpha(0)))
        using (ui.PushVar(UiStyleVar.WindowPadding, pad, pad))
        {
            try
            {
                if (ui.BeginChild(entry.ChildId, r.Width, r.Height, UiChildFlags.NavFlattened | (entry.Panel ? UiChildFlags.Padding : 0)))
                {
                    using (ui.FontSize(17 * s / (ui.Scale > 0 ? ui.Scale : 1)))
                        ran = UiWindowChrome.InvokeModPage(ui, entry.Owner, entry.DrawCall, entry.What);
                }
            }
            finally
            {
                ui.EndChild();  // also when the mod's drawing threw: the shell's window stays whole
            }
        }
        var ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (entry.DrawFailed is { } failed)
        {
            entry.DrawFailed = null;
            MenuSections.Fault(entry, "Draw", failed);
        }
        else if (ran && ms > MenuSections.DrawSlowMs && entry.Slow.Add(entry.Draw))
            MenuSections.Say(entry, LogLevel.Warn, $"{entry.What}: Draw took {ms:0} ms on the render thread (the frame waits for it): do slow work on the tick thread or in a task");
    }

    public bool Back(ShellPageContext ctx)
    {
        if (entry.Back is not { } f) return false;
        entry.Context.Bind(ctx, entry.Slot);
        var took = false;
        return MenuSections.Call(entry, f, d => took = ((Func<UiMenuPageContext, bool>)d)(entry.Context), "Back") && took;
    }

    public void Hints(ShellHintList hints, ShellPageContext ctx)
    {
        if (entry.Hints is not { } f) return;
        IReadOnlyList<UiHint>? list = null;
        if (!MenuSections.Call(entry, f, d => list = ((Func<IReadOnlyList<UiHint>>)d)(), "Hints") || list is null) return;
        foreach (var h in list)
        {
            if (h.Action is UiHintAction.Previous or UiHintAction.Next) continue;  // the shell's section keys
            hints.Add((ShellHintAction)h.Action, h.Label ?? "", h.Key ?? "", h.Disabled);
        }
    }

    public bool Open(string target, ShellPageContext ctx)
    {
        if (entry.Open is not { } f) return false;
        entry.Context.Bind(ctx, entry.Slot);
        var known = false;
        return MenuSections.Call(entry, f, d => known = ((Func<string, bool>)d)(target), "Open") && known;
    }

    public void Hidden()
    {
        if (entry.Hidden is { } f) MenuSections.Call(entry, f, static d => ((Action)d)(), "Hidden", evenRemoved: true);
    }

    /// <summary>Kiln's own code around the section threw (the shell's PageFault): the section goes, as when its Draw throws.</summary>
    internal void KilnFault(string what, Exception e) => MenuSections.Fault(entry, what, e);
}

/// <summary>The page of a mod's slot whose section went during this frame (Dispose or an unload on another thread, after the
/// frame's KilnShell.SyncMenuSections): nothing drawn, no hints; the next frame shows Mods. Render thread.</summary>
internal sealed class VacatedMenuPage : IKilnPage
{
    internal static readonly VacatedMenuPage Instance = new();

    public ShellSection Section => ShellSection.Mods;

    public int Badge => 0;

    public void Draw(UiDraw ui, ShellPageContext ctx) { }

    public bool Back(ShellPageContext ctx) => false;

    public void Hints(ShellHintList hints, ShellPageContext ctx) { }

    public bool Open(string target, ShellPageContext ctx) => false;
}
