// SPDX-License-Identifier: MIT
// The player's own bars, written to the game (Kiln.Ui, client only; internal): the layout the HUD editor saves (HudBars.cs, the
// "bars" section of _hud-layout.json) goes to kiln.ui.playerbars' set_bar_edits as owner 0, Kiln's own, which the table merges
// ahead of every mod's set: a mod never moves a bar the player has placed. The HUD page's editor shows its unsaved changes the same
// way while it holds the arrangement lease (Preview). Everything that touches the table is behind IBarEditsNative; the rules that
// decide what the page may offer (BarEditsSupport) and what is pushed when (the tick) are plain code the tests run with a fake.
// docs/kiln/services/player-bars.md "set_bar_edits"; docs/kiln/ui.md "The player's own bars in the HUD editor".
using System.Runtime.Loader;

namespace Kiln;

/// <summary>What the native table says about the bar edits.</summary>
/// <param name="Edits">KILN_UI_PLAYERBARS_EDITS_* of the last status: what works now (0 until the first edit installed the hooks).</param>
/// <param name="Reason">The table's own words for what is off (status.reason); empty when none.</param>
internal readonly record struct BarEditsStatus(uint Edits, string Reason);

/// <summary>The table's set_bar_edits and status, as the applier needs them (the tests give a fake).</summary>
internal interface IBarEditsNative
{
    /// <summary>The table has set_bar_edits (a kiln-core since 0.2.0-dev.33.5; an older one gives a smaller table).</summary>
    bool HasCall { get; }

    /// <summary>Calls <c>set_bar_edits(0, edits, count, layout)</c>: Kiln's own set. The native result (0 is OK).</summary>
    int Set(NativeBarEdit[] edits, NativeBarsLayout? layout);

    /// <summary>The table's status (prepare); null when it cannot be read.</summary>
    BarEditsStatus? Status();
}

/// <summary>Which of the edits the page may offer, and why not.</summary>
/// <param name="Bars">Moving, ordering, hiding, the colours and the status list work (or are not known to fail).</param>
/// <param name="Panel">The panel's tint works.</param>
/// <param name="BarsWhy">Why <paramref name="Bars"/> is off, in words; empty when on.</param>
/// <param name="PanelWhy">Why <paramref name="Panel"/> is off; empty when on.</param>
internal readonly record struct BarEditsSupport(bool Bars, bool Panel, string BarsWhy, string PanelWhy)
{
    /// <summary>Neither works.</summary>
    public bool None => !Bars && !Panel;

    /// <summary>What the page says when only part works or none: the reasons, one line each, empty when all works.</summary>
    public IEnumerable<string> Reasons
    {
        get
        {
            if (!Bars && BarsWhy.Length > 0) yield return BarsWhy;
            if (!Panel && PanelWhy.Length > 0 && PanelWhy != BarsWhy) yield return PanelWhy;
        }
    }
}

/// <summary>The rule for <see cref="BarEditsSupport"/>: the table's call, the two capability rows (sigdb features), and, once the
/// hooks went in, what the table's status says works.</summary>
internal static class BarEditsRule
{
    internal const uint EditsBars = 1u << 0, EditsPanel = 1u << 1;  // KILN_UI_PLAYERBARS_EDITS_*
    internal const string BarsRow = "ui.player_bar_edits", PanelRow = "ui.player_bar_panel";

    /// <param name="hasCall">The table has set_bar_edits.</param>
    /// <param name="barsRow">The row <see cref="BarsRow"/> is available.</param>
    /// <param name="barsRowWhy">Its sentence (what <c>Capabilities.Why</c> says).</param>
    /// <param name="panelRow">The row <see cref="PanelRow"/> is available.</param>
    /// <param name="panelRowWhy">Its sentence.</param>
    /// <param name="installed">Kiln has set edits, so the table's status says what works (its edits are 0 before).</param>
    /// <param name="status">The table's status; null when none was read.</param>
    /// <param name="refusal">The words of the table's refusal of Kiln's last set (it could not install on this build); null for none.</param>
    public static BarEditsSupport Assess(bool hasCall, bool barsRow, string barsRowWhy, bool panelRow, string panelRowWhy, bool installed,
        BarEditsStatus? status, string? refusal)
    {
        if (!hasCall)
        {
            var old = KilnText.T("hudbars.why.old");
            return new(false, false, old, old);
        }
        if (refusal is not null) return new(false, false, refusal, refusal);
        string bars = "", panel = "";
        if (!barsRow) bars = barsRowWhy.Length > 0 ? barsRowWhy : KilnText.T("hudbars.why.row");
        if (!panelRow) panel = panelRowWhy.Length > 0 ? panelRowWhy : KilnText.T("hudbars.why.row");
        if (installed && status is { } s)
        {
            // what the hooks say now: a kind that went in not working (a build the table could not install it on, a fault)
            var detail = s.Reason.Length > 0 && !s.Reason.Equals("ready", StringComparison.OrdinalIgnoreCase) ? s.Reason : "";
            var said = detail.Length > 0 ? detail : KilnText.T("hudbars.why.off");
            if (bars.Length == 0 && (s.Edits & EditsBars) == 0) bars = said;
            if (panel.Length == 0 && (s.Edits & EditsPanel) == 0) panel = said;
        }
        return new(bars.Length == 0, panel.Length == 0, bars, panel);
    }
}

/// <summary>The player's bars, pushed to the game as owner 0 on the game's UI tick.</summary>
internal static unsafe class PlayerBarEdits
{
    /// <summary>The table (tests give a fake).</summary>
    internal static IBarEditsNative Native = new LiveNative();

    /// <summary>What subscribes the UI tick (a test replaces it: the tests drive <see cref="Tick"/> themselves).</summary>
    internal static Action SubscribeTick = static () => Ui.Screens.EnsureTickInternal();

    /// <summary>Whether a world is played (tests give their own); the layout is pushed again when one starts.</summary>
    internal static Func<bool> InWorld = static () => Client.InGame;

    /// <summary>The clock of the status cache, in milliseconds (tests give their own).</summary>
    internal static Func<long> Clock = static () => Environment.TickCount64;

    private sealed record CachedStatus(BarEditsStatus? Status, long At);

    private static BarsLayout? _preview;                   // the editor's unsaved layout while it holds the lease (any thread)
    private static volatile BarsLayout _pushed = BarsLayout.None;  // what the table has of Kiln's (written on tick thread)
    private static volatile bool _installed;               // a non-empty set went in: the table's status is meaningful
    private static volatile string? _refusal;              // the table refused to install the edits on this game build
    private static bool _worldWas;
    private static volatile CachedStatus? _cachedStatus;   // published whole across UI tick and render threads (never tears)
    private static int _started;
    private static int _unloadHooked;
    private static long _pushes;

    /// <summary>Calls made to the table (tests: nothing is called for a player with no bars).</summary>
    internal static long Pushes => Interlocked.Read(ref _pushes);

    /// <summary>The layout the table has of Kiln's now (tests).</summary>
    internal static BarsLayout Pushed => _pushed;

    /// <summary>Kiln.Ui's start: the tick runs from here on, so a layout saved in the profile is applied at the first UI frame and a
    /// change of profile later. The tick does no more than compare two references while nothing changes.</summary>
    internal static void Startup()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        SubscribeTick();
    }

    /// <summary>The editor's unsaved layout, shown as Kiln's own set until <see cref="Preview"/> is called with null (apply or
    /// discard: the saved layout is then pushed). Any thread; the push is on the next UI tick.</summary>
    internal static void Preview(BarsLayout? layout)
    {
        Volatile.Write(ref _preview, layout);
        if (layout is not null) SubscribeTick();
    }

    /// <summary>The layout in effect: the editor's unsaved one while it has one, else the profile's.</summary>
    internal static BarsLayout Desired => Volatile.Read(ref _preview) ?? HudLayouts.ReadBars();

    /// <summary>Whether an editor currently holds an unsaved player-bars preview draft.</summary>
    internal static bool HasPreview => Volatile.Read(ref _preview) is not null;

    /// <summary>Every game UI frame on the game's UI thread: pushes Kiln's layout when it changed (the editor's change, a profile that
    /// was switched, the saved layout) or a world started. Nothing is called for a player who has no bars and never had.</summary>
    internal static void Tick()
    {
        HudLayouts.Load();  // the active profile (a switch is found here as well)
        var world = InWorld();
        var started = world && !_worldWas;
        _worldWas = world;
        var want = Desired;
        var pushed = _pushed;
        if (want == pushed && !(started && !want.IsEmpty)) return;
        if (want.IsEmpty && pushed.IsEmpty) return;
        Push(want);
    }

    private static void Push(BarsLayout layout)
    {
        if (!Native.HasCall)
        {
            _pushed = layout;  // nothing to ask: an older kiln-core
            return;
        }
        var plan = BarsNativePlan.Of(layout);
        var rc = Native.Set(plan.Edits, plan.Layout);
        Interlocked.Increment(ref _pushes);
        _pushed = layout;  // asked once: a refusal is not asked again until the layout changes
        _cachedStatus = null;  // read again at the next look
        if (rc == 0)
        {
            // clearing an empty set always returns OK in kiln-core even when install failed: only a non-empty push proves it works
            if (!plan.IsEmpty)
            {
                _refusal = null;
                _installed = true;
                HookUnload();
            }
            return;
        }
        // UNAVAILABLE: not installable on this build; anything else (too many owners) is the table's word as well
        var why = Native.Status() is { Reason.Length: > 0 } s && !s.Reason.Equals("ready", StringComparison.OrdinalIgnoreCase)
            ? s.Reason
            : KilnText.T("hudbars.why.refused", ("code", rc.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        _refusal = why;
        UiEngine.Log(LogLevel.Warn, "the player's bar layout was refused by kiln-core: " + why);
    }

    // Kiln's owner-0 set belongs to this managed life: clear it when Kiln.Ui unloads while the game stays running.
    private static void HookUnload()
    {
        if (Interlocked.Exchange(ref _unloadHooked, 1) != 0) return;
        try
        {
            var context = AssemblyLoadContext.GetLoadContext(typeof(PlayerBarEdits).Assembly);
            if (context != null) context.Unloading += static _ => Shutdown();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException) { }
    }

    /// <summary>Kiln.Ui stops: drops owner 0's set in kiln-core if this session ever pushed one.</summary>
    internal static void Shutdown()
    {
        if (!_installed && _pushed.IsEmpty) return;
        Volatile.Write(ref _preview, null);
        _pushed = BarsLayout.None;
        if (Native.HasCall)
        {
            Native.Set([], null);
            Interlocked.Increment(ref _pushes);
        }
    }

    /// <summary>What the page may offer now. Reads the table's status at most once a second, and only after an edit went in (looking
    /// at the page never installs the hooks).</summary>
    internal static BarEditsSupport Support()
    {
        var has = Native.HasCall;
        var installed = _installed;
        BarEditsStatus? status = null;
        if (has && installed)
        {
            var now = Clock();
            var cached = _cachedStatus;
            if (cached is null || now - cached.At >= 1000)
            {
                cached = new CachedStatus(Native.Status(), now);
                _cachedStatus = cached;
            }
            status = cached.Status;
        }
        // the sentences are built only for a row that is off (the page asks every frame)
        var bars = Capabilities.Is(BarEditsRule.BarsRow);
        var panel = Capabilities.Is(BarEditsRule.PanelRow);
        return BarEditsRule.Assess(has, bars, bars ? "" : Capabilities.Why(BarEditsRule.BarsRow), panel,
            panel ? "" : Capabilities.Why(BarEditsRule.PanelRow), installed, status, _refusal);
    }

    internal static void ResetForTests()
    {
        _preview = null;
        _pushed = BarsLayout.None;
        _installed = false;
        _refusal = null;
        _worldWas = false;
        _cachedStatus = null;
        Volatile.Write(ref _started, 0);
        _pushes = 0;
        Native = new LiveNative();
        SubscribeTick = static () => Ui.Screens.EnsureTickInternal();
        InWorld = static () => Client.InGame;
        Clock = static () => Environment.TickCount64;
    }

    // ---- the real table ----

    private sealed class LiveNative : IBarEditsNative
    {
        public bool HasCall => Fn() != null;

        // set_bar_edits is the table's tenth member, after the nine PlayerBarsNative.Table has: read through the header's size, so a
        // table of an older kiln-core (without it) is told apart from one that has it
        private static delegate* unmanaged[Cdecl]<ulong, NativeBarEdit*, uint, NativeBarsLayout*, int> Fn()
        {
            var t = PlayerBarsNative.T;
            if (t == null || t->Header.Size < (uint)(sizeof(PlayerBarsNative.Table) + sizeof(nint))) return null;
            return (delegate* unmanaged[Cdecl]<ulong, NativeBarEdit*, uint, NativeBarsLayout*, int>)*(nint*)((byte*)t + sizeof(PlayerBarsNative.Table));
        }

        public int Set(NativeBarEdit[] edits, NativeBarsLayout? layout)
        {
            var fn = Fn();
            if (fn == null) return PlayerBarsNative.Unavailable;
            var l = layout.GetValueOrDefault();
            fixed (NativeBarEdit* e = edits)
                return fn(0, edits.Length == 0 ? null : e, (uint)edits.Length, layout is null ? null : &l);
        }

        public BarEditsStatus? Status()
        {
            var t = PlayerBarsNative.T;
            if (t == null) return null;
            var st = new PlayerBarsNative.NativeStatus { Size = (uint)sizeof(PlayerBarsNative.NativeStatus) };
            // Prepare fills status->reason on UNAVAILABLE too (kiln_ui_playerbars.h)
            var rc = t->Prepare(&st);
            if (rc != PlayerBarsNative.Ok && rc != PlayerBarsNative.Unavailable) return null;
            return new BarEditsStatus(st.Edits, PlayerBarsNative.ReadReason(&st));
        }
    }
}
