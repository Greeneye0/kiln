// SPDX-License-Identifier: MIT
// The Kiln shell's Tools page under Developer (lane C4, plate 06): Log (kiln.log's last lines in order, following new ones, by
// level), Hooks (Kiln's overlay hooks, and the game functions hooked by owner from kiln/state/hooks.json), Status (the
// overlay surface and frame, Kiln's windows, the game screen, the network's counters, admission and the replication
// inspector that moved here from the old Network tab, and the developer windows to open); the inspector shows the session's
// health and sends a test notice. Files are read on a worker only while their tab shows. Without kiln.ui.widgets today's
// Overlay tab shows instead. Render thread only (apart from the worker's reads).
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

namespace Kiln;

internal static partial class KilnShell
{
    static partial void ToolsPage(ref IKilnPage? page) => page = new PageTools();
}

/// <summary>The Tools page.</summary>
internal sealed class PageTools : IKilnPage
{
    private readonly SystemDraw _d = new();
    private readonly UiScrollList _log = new();
    private readonly KilnLogTail _tail = new();
    private volatile HooksSummary? _hooks;
    private volatile CommunityFunction[] _community = [];
    private int _tab, _level, _busy, _logShown;
    private long _logAt = long.MinValue, _hooksAt = long.MinValue;
    private bool _raw;
    private bool _focusTabs = true;

    /// <summary>The developer windows of Kiln.DevTools (their key bindings toggle them): id and the title's text key.</summary>
    private static readonly string[] DevWindows = ["systems", "types", "bindings", "resources", "hooks", "log", "status", "console"];

    public ShellSection Section => ShellSection.Tools;

    /// <summary>Tests and the preview: these log rows (oldest first), and kiln.log no longer read.</summary>
    internal void SetLogForTests(LogRow[] rows, LogRowLevel? minimum = null)
    {
        _tail.Rows = rows;
        _level = minimum is { } level ? (int)level + 1 : 0;
        _logAt = long.MaxValue / 2;
    }

    public int Badge => 0;

    // ---- the shell's calls ----

    public void Draw(UiDraw ui, ShellPageContext ctx)
    {
        if (!UiWidgets.Available)
        {
            ShellLegacyPages.For(Section).Draw(ui, ctx);
            return;
        }
        var d = _d.Begin(ui, ctx);
        Read();
        var split = SystemSplit.Of(ctx.Content, d.S);
        DrawBook(d, split.Book);
        DrawInfo(d, split.Info);
    }

    public void Hidden() => _focusTabs = true;

    public bool Back(ShellPageContext ctx)
    {
        if (!UiWidgets.Available || !_raw) return false;
        _raw = false;
        return true;
    }

    public void Hints(ShellHintList hints, ShellPageContext ctx)
    {
        if (!UiWidgets.Available) return;
        // the shell's own Sections, Choose and Back (plates 05 and 06)
    }

    public bool Open(string target, ShellPageContext ctx)
    {
        // "log", "hooks", "status": that tab
        var i = Array.IndexOf(["log", "hooks", "status"], target);
        if (i < 0) return false;
        _tab = i;
        return true;
    }

    // ---- the files (a worker, while the tab shows) ----

    private void Read()
    {
        var now = Environment.TickCount64;
        var log = _tab == 0 && (_logAt == long.MinValue || now - _logAt >= 500);
        var hooks = _tab == 1 && (_hooksAt == long.MinValue || now - _hooksAt >= 5000);
        if (!log && !hooks) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        if (log) _logAt = now;
        if (hooks) _hooksAt = now;
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in ModCatalog.Snapshot(TimeSpan.FromSeconds(5)).AllParts()) names.TryAdd(m.Id, m.Name);
        string? Name(string id) => names.TryGetValue(id, out var n) ? n : null;
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try
            {
                if (log) _tail.Pass(Path.Combine(KilnPaths.Root, "logs", "kiln.log"), Name);
                if (hooks)
                {
                    _community = CommunityFunction.Snapshot();
                    var path = Path.Combine(KilnPaths.State, "hooks.json");
                    if (File.Exists(path) && new FileInfo(path).Length < 8 << 20)
                    {
                        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var r = new StreamReader(fs);
                        _hooks = HooksSummary.Read(r.ReadToEnd(), Name);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // being rewritten: the next pass reads it
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                UiEngine.Log(LogLevel.Debug, "the Tools page could not read a file: " + e.Message);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }, null);
    }

    // ---- the book ----

    private bool Interactive(ShellPageContext ctx) => ctx.Nav.IsOpen && ctx.Section == Section && !ctx.ModalUp;

    private void DrawBook(SystemDraw d, PageRect b)
    {
        var ui = d.Ui;
        ui.PlaceNextWidget(b.X, b.Y, b.Right, b.Bottom);
        if (!ui.BeginGamePanel("##kiln.tools.book", UiPanelStyle.Book)) return;
        try
        {
            var top = d.Head(b, KilnText.T("toolspage.title"), null);
            float x0 = b.X + d.U(32), x1 = b.Right - d.U(32);
            // the tabs (style.css .tabs: the page's three views)
            string[] tabs = [KilnText.T("toolspage.tab.log"), KilnText.T("toolspage.tab.hooks"), KilnText.T("toolspage.tab.status")];
            ui.PlaceNextWidget(x0, top - d.U(10), x1, top + d.U(34));
            // The rail can switch sections while the outgoing page is still drawing. Take focus on
            // the first interactive Tools frame, even if the outgoing page took the shell's request.
            if (Interactive(d.Ctx) && (d.Ctx.WantsDefaultFocus() || _focusTabs || d.Ctx.Entry == ShellEntry.Reselected))
            {
                ui.FocusKeyboardHere();
                _focusTabs = false;
            }
            var tab = _tab;
            if (ui.TabStrip("##kiln.tools.tabs", tabs, ref tab) && tab != _tab)
            {
                _tab = tab;
                _raw = false;
            }
            var y = top + d.U(44);
            if (_tab == 0) Log(d, x0, x1, y);
            else
            {
                d.At(b.X + d.U(1), y);
                var open = ui.BeginChild("##kiln.tools.body" + _tab, b.Width - d.U(2), Math.Max(d.U(40), b.Bottom - y - d.U(24)), UiChildFlags.NavFlattened,
                    UiWindowFlags.NoScrollbar | UiWindowFlags.NoBackground);
                try
                {
                    if (open)
                    {
                        var c = ui.Cursor;
                        float cx0 = c.WindowX + d.U(31), cx1 = c.WindowX + c.WindowWidth - d.U(31);
                        var end = _tab == 1 ? Hooks(d, cx0, cx1, c.WindowY - c.ScrollY) : Status(d, cx0, cx1, c.WindowY - c.ScrollY);
                        d.At(cx0, end + d.U(24));
                        ui.Selectable("##kiln.tools.end", false, 1, 1, UiSelectableFlags.Disabled);
                        var after = ui.Cursor;
                        d.ScrollRail(c.WindowX + c.WindowWidth - d.U(12), c.WindowY + d.U(6), c.WindowY + c.WindowHeight - d.U(6), after.ScrollY,
                            after.ScrollMaxY);
                    }
                }
                finally
                {
                    ui.EndChild();
                }
            }
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    // ---- Log ----

    private string[]? _levels;
    private int _levelsGen = -1;
    private (LogRow[] All, int Level, List<LogRow> Rows) _rowsOf = ([], -1, []);
    private string[] _rowIds = [];
    private ulong _logFrame;

    private void Log(SystemDraw d, float x0, float x1, float y)
    {
        var ui = d.Ui;
        if (_levels is null || _levelsGen != KilnText.Generation)
        {
            _levelsGen = KilnText.Generation;
            _levels = [KilnText.T("toolspage.level.all"), KilnText.T("toolspage.level.info"), KilnText.T("toolspage.level.warning"), KilnText.T("toolspage.level.error")];
        }
        // as wide as its longest word (a translation is longer than "All levels")
        var boxW = d.U(170);
        foreach (var l in _levels) boxW = Math.Max(boxW, d.Measure(l, GameTextStyle.UiControl).W + d.U(PageMods.SelectChrome));
        boxW = Math.Min(boxW, Math.Max(d.U(170), (x1 - x0) / 2));
        var bottom = d.Divider(x0, x1 - boxW - d.U(14), y, KilnText.T("toolspage.session_log"));
        var rowsY = Math.Max(bottom, y + d.U(58)) + d.U(6);
        // Take one snapshot for both navigation and drawing. Rotation may remove even the
        // last matching row. Only move focus if the log had it on the preceding frame.
        var all = _tail.Rows;
        FilterRows(all);
        var interactive = Interactive(d.Ctx);
        var fromLog = interactive && _logFrame + 1 == ui.FrameNumber && _logShown > 0 && _log.Focused;
        _logFrame = ui.FrameNumber;
        var count = _rowsOf.Rows.Count;
        if (fromLog && count > 0 && _log.Selected >= count) _log.Reveal(); // the list clamps to its new last row
        // ImGui can score a rail item closer than the filter or log. Link their adjoining
        // edges explicitly, leaving the list in charge of movement between rows.
        var leaveLog = fromLog && (count == 0 || (_log.Selected == 0 &&
            (ui.KeyPressed(UiKey.Up, repeat: true) || ui.KeyPressed(UiKey.GamepadDpadUp, repeat: true))));
        // On the way out, submit the focused row first. Otherwise ImGui restores the list's
        // child window when it sees that row and cancels the focus request in the parent.
        if (leaveLog) LogRows(d, x0, x1, rowsY, enterLog: false);
        ui.PlaceNextWidget(x1 - boxW, y + d.U(4), x1, y + d.U(51));
        if (leaveLog) ui.FocusKeyboardHere();
        var level = _level;
        if (ui.Dropdown("##kiln.tools.level", ref level, _levels) && level != _level)
        {
            _level = level;
            _log.ScrollToTop();
            FilterRows(all);
        }
        if (leaveLog) return;
        var filter = ui.LastWidget;
        var enterLog = interactive && filter.Focused && !filter.Active &&
            (ui.KeyPressed(UiKey.Down, repeat: true) || ui.KeyPressed(UiKey.GamepadDpadDown, repeat: true));
        LogRows(d, x0, x1, rowsY, enterLog);
    }

    private void FilterRows(LogRow[] all)
    {
        // in the order written (plate 06); the level filter keeps that level and the ones above it (filtered again only when
        // the tail has new rows or the level changed)
        if (!ReferenceEquals(all, _rowsOf.All) || _rowsOf.Level != _level)
        {
            var list = new List<LogRow>(all.Length);
            foreach (var r0 in all)
                if (_level == 0 || (int)r0.Level >= _level - 1) list.Add(r0);
            _rowsOf = (all, _level, list);
        }
    }

    private void LogRows(SystemDraw d, float x0, float x1, float y, bool enterLog)
    {
        var ui = d.Ui;
        var rows = _rowsOf.Rows;
        // new lines while the list shows its end (and does not fit): it follows them, the newest selected
        if (rows.Count > _logShown && _logShown > 0 && !_log.Fits && (_log.AtBottom || _log.Selected == _logShown - 1))
        {
            _log.Selected = rows.Count - 1;
            _log.Reveal();
        }
        _logShown = rows.Count;
        if (rows.Count == 0)
        {
            var words = KilnText.T(_rowsOf.All.Length == 0 ? "toolspage.log_empty" : "toolspage.log_none_level");
            d.Paragraph(x0, y + d.U(8), x1 - x0, words, GameTextStyle.UiBody, 22, UiToken.Sub, maxLines: 3);
            return;
        }
        // The empty message draws at absolute coordinates. Only the list submits an item at the cursor.
        d.At(x0, y);
        if (!_log.Begin(ui, "##kiln.tools.log", rows.Count, 83)) return;
        try
        {
            var first = _log.FullyVisible.First >= 0 ? _log.FullyVisible.First : _log.Visible.First;
            foreach (var i in _log.Visible)
            {
                if (enterLog && i == first) ui.FocusKeyboardHere();
                var r = rows[i];
                var (word, tone) = r.Level switch
                {
                    LogRowLevel.Error => (KilnText.T("toolspage.level.error"), UiTone.Bad),
                    LogRowLevel.Warning => (KilnText.T("toolspage.level.warning"), UiTone.Warn),
                    _ => (KilnText.T("toolspage.level.info"), UiTone.Info),
                };
                // the list's row (its place, selection, focus fill, sounds) with plate 06's content over it: the time, the
                // words in bold over their source, the level's badge
                if (i >= _rowIds.Length) _rowIds = [.. Enumerable.Range(0, Math.Max(KilnLogTail.MaxRows, i + 1)).Select(k => "##kiln.tools.l" + k)];
                if (ui.ListRow(_rowIds[i], new UiRowContent { SmallIcon = true, Height = 83 }, new UiWidgetOptions { Selected = i == _log.Selected }))
                    _log.Selected = i;
                var st = ui.LastWidget;
                if (st.Width <= 0) continue;
                var fill = st.Focused && d.Ctx.NavVisible;
                var cy = (st.MinY + st.MaxY) / 2;
                var (_, tth) = d.Measure("0", GameTextStyle.UiSecondary, 18);
                d.Text(st.MinX + d.U(2), cy - tth / 2, r.Time, GameTextStyle.UiSecondary, 18, fill ? UiToken.FocusSub : UiToken.Muted);
                var badgeLeft = d.Badge(st.MaxX - d.U(2), cy, word, tone);
                var tx = st.MinX + d.U(84);
                var room = badgeLeft - d.U(16) - tx;
                var (_, nh) = d.Measure("Ag", GameTextStyle.UiListName, 23);
                var (_, sh) = d.Measure("Ag", GameTextStyle.UiSecondary, 18);
                var ty = cy - (nh + d.U(4) + sh) / 2;
                d.Text(tx, ty, d.Fit(r.Text, GameTextStyle.UiListName, 23, room), GameTextStyle.UiListName, 23, fill ? UiToken.FocusInk : UiToken.Ink);
                d.Text(tx, ty + nh + d.U(4), d.Fit(r.Source, GameTextStyle.UiSecondary, 18, room), GameTextStyle.UiSecondary, 18,
                    fill ? UiToken.FocusSub : UiToken.Sub);
            }
        }
        finally
        {
            _log.End();
        }
    }

    // ---- Hooks ----

    private float Hooks(SystemDraw d, float x0, float x1, float y)
    {
        var st = Ui.Status;
        y = d.Divider(x0, x1, y, KilnText.T("toolspage.overlay_hooks"));
        y = State(d, x0, x1, y, KilnText.T("toolspage.hook.present"), st.Hooked);
        y = State(d, x0, x1, y, KilnText.T("toolspage.hook.device"), st.Device);
        y = State(d, x0, x1, y, KilnText.T("toolspage.hook.swapchain"), st.Swapchain);
        y = State(d, x0, x1, y, KilnText.T("toolspage.hook.window"), st.Window);
        y = State(d, x0, x1, y, KilnText.T("toolspage.hook.game_menus"), Capabilities.Is("ui.screens"));
        y = State(d, x0, x1, y, KilnText.T("toolspage.hook.menu_entry"), Capabilities.Is("ui.main_menu") || Capabilities.Is("ui.system_menu"));
        y = State(d, x0, x1, y, KilnText.T("toolspage.hook.controller"), UiWidgets.Input.Live || UiNative.PadKeysAvailable);
        y = State(d, x0, x1, y, KilnText.T("toolspage.hook.mouse_keys"), UiNative.MouseKeysAvailable);
        var community = _community;
        if (community.Length != 0)
        {
            y = d.Divider(x0, x1, y + d.U(14), KilnText.T("toolspage.community_functions"));
            foreach (var row in community)
            {
                var active = row.State is "resolved" or "hooked";
                y = d.Pair(x0, x1, y, row.Id, active ? ToolsWords.N(row.Hooks) : KilnText.T("toolspage.function_off"),
                    active ? UiToken.Ink : UiToken.Warn);
            }
        }
        var h = _hooks;
        y = d.Divider(x0, x1, y + d.U(14), KilnText.T("toolspage.game_hooks"));
        if (h is null)
        {
            y += d.Paragraph(x0, y + d.U(6), x1 - x0, KilnText.T("toolspage.hooks_none"), GameTextStyle.UiBody, 22, UiToken.Sub, maxLines: 3) + d.U(12);
            return y;
        }
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.hooks.targets"), ToolsWords.N(h.Targets));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.hooks.links"), ToolsWords.N(h.Links));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.hooks.patches"), ToolsWords.N(h.Patches));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.hooks.foreign"), ToolsWords.N(h.Foreign), h.Foreign > 0 ? UiToken.Warn : UiToken.Ink);
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.hooks.overlaps"), ToolsWords.N(h.Overlaps), h.Overlaps > 0 ? UiToken.Warn : UiToken.Ink);
        if (h.Owners.Count > 0)
        {
            y = d.Divider(x0, x1, y + d.U(14), KilnText.T("toolspage.hooks.by_owner"));
            foreach (var (owner, links) in h.Owners) y = d.Pair(x0, x1, y, owner, ToolsWords.N(links), UiToken.Sub);
        }
        return y;
    }

    // a line with a Ready / Off badge on the right
    private static float State(SystemDraw d, float x0, float x1, float y, string name, bool on)
    {
        var h = d.U(46);
        var (_, nh) = d.Measure("Ag", GameTextStyle.UiControl, 21);
        d.Text(x0, y + (h - nh) / 2, name, GameTextStyle.UiControl, 21, UiToken.Sub);
        d.Badge(x1, y + h / 2, KilnText.T(on ? "toolspage.ready" : "toolspage.off"), on ? UiTone.Ok : UiTone.Neutral);
        d.Rule(x0, x1, y + h - d.U(1), UiToken.Rule, 0.4f);
        return y + h;
    }

    // ---- Status ----

    private float Status(SystemDraw d, float x0, float x1, float y)
    {
        var ui = d.Ui;
        var st = Ui.Status;
        var ci = System.Globalization.CultureInfo.CurrentCulture;
        y = d.Divider(x0, x1, y, KilnText.T("toolspage.status.overlay"));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.status.surface"), KilnText.T("toolspage.status.size", ("w", st.Width), ("h", st.Height)));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.status.output"), KilnText.T(st.Format switch
        {
            64 => "toolspage.status.hdr10",
            97 => "toolspage.status.scrgb",
            _ => "toolspage.status.sdr",
        }));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.status.frame"), KilnText.T("toolspage.status.ms", ("ms", st.FrameMs.ToString("0.00", ci))));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.status.frames"), ToolsWords.N(st.FramesDrawn) + " / " + ToolsWords.N(st.Presents));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.status.scale"), st.Scale.ToString("0.00", ci) + " · " + UiGameLook.Scale.Scale.ToString("0.00", ci));
        if (st.Error.Length > 0) y += d.Paragraph(x0, y + d.U(8), x1 - x0, st.Error, GameTextStyle.UiControl, 20, UiToken.Bad, maxLines: 4) + d.U(12);
        y = d.Divider(x0, x1, y + d.U(14), KilnText.T("toolspage.status.windows"));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.status.mod_windows"), ToolsWords.N(UiEngine.Windows.Count(w => w.Open)) + " / " + ToolsWords.N(UiEngine.Windows.Length));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.status.screens"), ToolsWords.N(UiEngine.OpenScreens().Count));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.status.handlers"), ToolsWords.N(UiEngine.FrameHandlers.Count));
        try
        {
            var g = Ui.Screens.Current;
            y = d.Pair(x0, x1, y, KilnText.T("toolspage.status.game_screen"), TextFit.Humanize(g.Kind.ToString()));
            if (_raw) y = d.Pair(x0, x1, y, "#", $"{g.Kind} / {g.State} / {g.Hud} / {g.Frame}", UiToken.Muted);
        }
        catch (Exception) { }  // no game UI hooks here
        y = Network(d, x0, x1, y);
        y = d.Divider(x0, x1, y + d.U(14), KilnText.T("toolspage.status.dev_windows"));
        y += d.Paragraph(x0, y + d.U(4), x1 - x0, KilnText.T("toolspage.status.dev_text"), GameTextStyle.UiSecondary, 18, UiToken.Sub, maxLines: 3) + d.U(14);
        var any = false;
        foreach (var id in DevWindows)
        {
            if (KeyBindings.Find("kiln.devtools." + id) is not { OnPress: { } open }) continue;
            any = true;
            d.At(x0, y);
            if (ui.ActionButton(KilnText.T("dev." + id + ".title") + "##kiln.tools.dev." + id, UiButtonKind.Secondary, new UiWidgetOptions { Compact = true }))
            {
                try { open(); }
                catch (Exception e) { UiEngine.Log(LogLevel.Warn, $"the {id} developer window did not open: {e.Message}"); }
            }
            y += d.U(40 + 10);
        }
        if (!any) y += d.Paragraph(x0, y, x1 - x0, KilnText.T("toolspage.status.dev_none"), GameTextStyle.UiSecondary, 18, UiToken.Muted, maxLines: 2);
        d.At(x0, y + d.U(14));
        if (ui.ActionButton((_raw ? KilnText.T("conflictspage.hide_raw") : KilnText.T("conflictspage.show_raw")) + "##kiln.tools.raw", UiButtonKind.Secondary,
                new UiWidgetOptions { Compact = true }))
            _raw = !_raw;
        return y + d.U(14 + 40);
    }

    // the network's counters, admission and the replication inspector (the old Network tab's developer half)
    private float Network(SystemDraw d, float x0, float x1, float y)
    {
        try
        {
            return NetworkLines(d, x0, x1, y);
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or MissingMethodException)
        {
            return y;  // Kiln.Network or Kiln.Replication absent
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private float NetworkLines(SystemDraw d, float x0, float x1, float y)
    {
        var st = Kiln.Network.Status;
        y = d.Divider(x0, x1, y + d.U(14), KilnText.T("toolspage.status.network"));
        var role = st.ServerRole && st.ClientRole ? KilnText.T("network.role.both") : st.ServerRole ? KilnText.T("network.role.server")
                 : st.ClientRole ? KilnText.T("network.role.client") : KilnText.T("network.role.none");
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.net.state"), KilnText.T(st.Available ? "toolspage.ready" : "toolspage.off"));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.net.role"), role);
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.net.messages"), ToolsWords.N(st.FramesIn) + " / " + ToolsWords.N(st.FramesOut));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.net.dropped"), ToolsWords.N(st.Dropped), st.Dropped > 0 ? UiToken.Warn : UiToken.Ink);
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.net.channels"), ToolsWords.N(st.Channels));
        y = d.Pair(x0, x1, y, KilnText.T("toolspage.net.largest"), KilnText.T("toolspage.net.bytes", ("n", ToolsWords.N(st.MaxFrame))));
        if (_raw)
            foreach (var ch in Kiln.Network.Channels)
                y = d.Pair(x0, x1, y, "# " + ch.Name, ToolsWords.N(ch.MessagesIn) + " / " + ToolsWords.N(ch.MessagesOut), UiToken.Muted);
        if (st.ServerRole)
            foreach (var line in NetAdmission.StatusLines())
                y += d.Paragraph(x0, y + d.U(6), x1 - x0, line, GameTextStyle.UiSecondary, 18, UiToken.Sub, maxLines: 3) + d.U(6);
        return Replication(d, x0, x1, y);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static float Replication(SystemDraw d, float x0, float x1, float y)
    {
        if (!ReplicationView.Available) return y;
        y = d.Divider(x0, x1, y + d.U(14), KilnText.T("network.repl.caption"));
        var on = ReplicationView.CountingOn;
        var h = d.U(64);
        var (_, nh) = d.Measure("Ag", GameTextStyle.UiControl, 21);
        d.Text(x0, y + (h - nh) / 2, d.Fit(KilnText.T("network.repl.count"), GameTextStyle.UiControl, 21, x1 - x0 - d.U(100)), GameTextStyle.UiControl, 21, UiToken.Sub);
        d.Ui.PlaceNextWidget(x1 - d.U(84), y + h / 2 - d.U(20), x1, y + h / 2 + d.U(20));
        if (d.Ui.Toggle("##kiln.tools.repl", ref on)) ReplicationView.SetCounting(on);
        y += h;
        if (!on) return y + d.Paragraph(x0, y + d.U(4), x1 - x0, KilnText.T("network.repl.off"), GameTextStyle.UiSecondary, 18, UiToken.Sub, maxLines: 4);
        foreach (var line in ReplicationView.Lines.Take(40))
            y += d.Paragraph(x0, y + d.U(4), x1 - x0, line, GameTextStyle.UiSecondary, 17, UiToken.Sub, maxLines: 2) + d.U(4);
        return y;
    }

    // ---- the inspector: health and the test notice ----

    private void DrawInfo(SystemDraw d, PageRect r)
    {
        var ui = d.Ui;
        ui.PlaceNextWidget(r.X, r.Y, r.Right, r.Bottom);
        if (!ui.BeginGamePanel("##kiln.tools.info", UiPanelStyle.Framed)) return;
        try
        {
            float x0 = r.X + d.U(35), x1 = r.Right - d.U(35);
            // Keep all four status rows above the button. Drop the ornament and shorten the introduction first.
            var width = x1 - x0;
            var caption = KilnText.T("toolspage.info.caption");
            var title = KilnText.T("toolspage.info.title");
            var intro = KilnText.T("toolspage.info.text");
            var buttonTop = d.FootBottom(r) - d.U(49);
            var limit = buttonTop - d.U(12 + 4 * 42 + 16 + 10) - d.Line(GameTextStyle.UiCaption, 16);
            var gap = d.U(12 + SystemDraw.InfoSectionGap);
            var motif = d.InfoBodyTop(r, caption, title, true) + gap +
                        d.Kit.ParagraphHeight(intro, GameTextStyle.UiBody, 24, width, 3, 1.36f) <= limit;
            if (!motif && d.InfoBodyTop(r, caption, title, false) > limit)
                title = d.Fit(title, GameTextStyle.UiWindowTitle, 43, width);
            var y = d.InfoTop(r, "icons.genericIcons.settings", caption, title, motif);
            var lines = Math.Min(3, d.LinesIn(limit - y - gap, GameTextStyle.UiBody, 24, 1.36f));
            if (lines > 0) y += d.Paragraph(x0, y, width, intro, GameTextStyle.UiBody, 24, UiToken.Sub, maxLines: lines, lineGap: 1.36f) + gap;
            y = d.Divider(x0, x1, y, KilnText.T("toolspage.info.services"));
            var st = Ui.Status;
            var overlayOk = st.Hooked && st.Swapchain && st.Error.Length == 0;
            y = BadgeLine(d, x0, x1, y, KilnText.T("toolspage.info.overlay"), KilnText.T(overlayOk ? "toolspage.ready" : "toolspage.off"), overlayOk ? UiTone.Ok : UiTone.Warn);
            var (net, tone) = NetWord();
            y = BadgeLine(d, x0, x1, y, KilnText.T("toolspage.info.network"), net, tone);
            var hooks = (st.Hooked ? 1 : 0) + (st.Device ? 1 : 0) + (st.Swapchain ? 1 : 0) + (st.Window ? 1 : 0);
            y = d.Pair(x0, x1, y, KilnText.T("toolspage.info.hooks"), hooks + " / 4", hooks == 4 ? UiToken.Ink : UiToken.Warn);
            var failed = ModCatalog.Snapshot(TimeSpan.FromSeconds(5)).Problems;
            d.Pair(x0, x1, y, KilnText.T("toolspage.info.failed"), ToolsWords.N(failed), failed > 0 ? UiToken.Bad : UiToken.Ink);
            d.At(x0, buttonTop);
            var notice = KilnText.T("toolspage.test_notice");
            var label = d.Fit(notice, GameTextStyle.UiButton, 0, width - d.U(2 * UiKit.ButtonPadUnits));
            if (ui.ActionButton(label + "###kiln.tools.toast", UiButtonKind.Primary))
            {
                Hud.Toast(KilnText.T("overlay.test_toast_text"), ToastKind.Success);
                UiGameLook.PlaySound(UiSound.Notice);
            }
            if (label != notice && (ui.LastWidget.Hovered || ui.LastWidget.Focused)) d.Tip(x0, buttonTop, notice, r.Right);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    private static (string, UiTone) NetWord()
    {
        try
        {
            return NetWordCore();
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or MissingMethodException)
        {
            return (KilnText.T("toolspage.off"), UiTone.Neutral);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (string, UiTone) NetWordCore()
    {
        if (!Kiln.Network.Status.Available) return (KilnText.T("toolspage.off"), UiTone.Neutral);
        if (Kiln.Network.Server is { } s)
            return s.State switch
            {
                NetPeerState.Ready => (KilnText.T("toolspage.net.synced"), UiTone.Ok),
                NetPeerState.Vanilla => (KilnText.T("serverpage.state.vanilla"), UiTone.Warn),
                NetPeerState.Rejected => (KilnText.T("serverpage.state.refused"), UiTone.Bad),
                _ => (KilnText.T("serverpage.state.joining"), UiTone.Info),
            };
        return Kiln.Network.Status.ServerRole ? (KilnText.T("serverpage.state.hosting"), UiTone.Ok) : (KilnText.T("toolspage.ready"), UiTone.Ok);
    }

    private static float BadgeLine(SystemDraw d, float x0, float x1, float y, string name, string word, UiTone tone)
    {
        var h = d.U(42);
        var (_, nh) = d.Measure("Ag", GameTextStyle.UiControl, 21);
        d.Text(x0, y + (h - nh) / 2, d.Fit(name, GameTextStyle.UiControl, 21, x1 - x0 - d.BadgeWidth(word) - d.U(8)), GameTextStyle.UiControl, 21, UiToken.Sub);
        d.Badge(x1, y + h / 2, word, tone);
        d.Rule(x0, x1, y + h - d.U(1), UiToken.Rule, 0.4f);
        return y + h;
    }
}
