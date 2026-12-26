// SPDX-License-Identifier: MIT
// The Kiln shell's Conflicts page (lane C4, plate 05): the Gate's records two or more mods change (the registry report:
// definitions with each mod's value and the one in effect; live values the mods hold together), as readable rows, with the
// change history of the chosen record in the inspector (applied order, the effective writer and value, why). Names only;
// "# Show raw ID" reveals the record's place and the registry's own sentence. The rail's number is how many records
// overlap. The report is read on a worker (kiln.registry report_json, else kiln/state/registry.json), at most every few
// seconds. Without kiln.ui.widgets today's note shows instead. Render thread only (apart from the worker's read).
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

namespace Kiln;

internal static partial class KilnShell
{
    static partial void ConflictsPage(ref IKilnPage? page) => page = new PageConflicts();
}

/// <summary>The Conflicts page.</summary>
internal sealed class PageConflicts : IKilnPage
{
    private readonly SystemDraw _d = new();
    private volatile IReadOnlyList<GateRecord>? _records;
    private volatile bool _unavailable;
    private long _readAt = long.MinValue;
    private int _busy;
    private int _chosen;
    private bool _raw;
    private string[] _hitIds = [], _focusKeys = [];

    /// <summary>How often the report is read again while the shell shows (milliseconds).</summary>
    internal const long ReadEveryMs = 5000;

    /// <summary>Tests: the records instead of the report.</summary>
    internal void SetForTests(IReadOnlyList<GateRecord>? records)
    {
        _records = records;
        _readAt = long.MaxValue / 2;
    }

    public ShellSection Section => ShellSection.Conflicts;

    public int Badge
    {
        get
        {
            Kick();
            return _records?.Count ?? 0;
        }
    }

    // ---- reading the report (a worker) ----

    private void Kick()
    {
        var now = Environment.TickCount64;
        if (_readAt != long.MinValue && now - _readAt < ReadEveryMs) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        _readAt = now;
        // the mods' names now (the catalog's snapshot is the render thread's), for the worker
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in ModCatalog.Snapshot(TimeSpan.FromSeconds(5)).AllParts()) names.TryAdd(m.Id, m.Name);
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try
            {
                var read = ConflictsModel.Read(ReportText(), id => names.GetValueOrDefault(id),
                    CommunityFunction.Snapshot());
                _unavailable = read is null;
                _records = read ?? [];
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _unavailable = true;
                _records ??= [];  // "not here", never "Reading…" for good
                UiEngine.Log(LogLevel.Debug, "the Conflicts page could not read the registry report: " + e.Message);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }, null);
    }

    /// <summary>The largest report the page reads (characters of kiln.registry's, bytes of registry.json): a bigger one is
    /// "not here" (its parse every few seconds would cost more than the page is worth).</summary>
    internal const int MaxReport = 8 << 20;

    // kiln.registry's report now, else the last one written to kiln/state/registry.json (null: none)
    private static string? ReportText()
    {
        try
        {
            if (RegistryReads.Backend() is { } b && b.Report(out var json) == RegistryReads.Ok && json.Length > 0)
                return json.Length <= MaxReport ? json : null;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException) { }
        var path = Path.Combine(KilnPaths.State, "registry.json");
        if (!File.Exists(path) || new FileInfo(path).Length > MaxReport) return null;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs);
        return r.ReadToEnd();
    }

    // ---- the shell's calls ----

    public void Draw(UiDraw ui, ShellPageContext ctx)
    {
        if (!UiWidgets.Available)
        {
            ShellLegacyPages.For(Section).Draw(ui, ctx);
            return;
        }
        Kick();
        var d = _d.Begin(ui, ctx);
        var records = _records ?? [];
        if (_chosen >= records.Count) _chosen = Math.Max(0, records.Count - 1);
        var split = SystemSplit.Of(ctx.Content, d.S);
        DrawBook(d, split.Book, records);
        DrawInfo(d, split.Info, records.Count > 0 ? records[_chosen] : null, records.Count);
    }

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

    public bool Open(string target, ShellPageContext ctx) => false;

    // ---- the book: the records ----

    private void DrawBook(SystemDraw d, PageRect b, IReadOnlyList<GateRecord> records)
    {
        var ui = d.Ui;
        ui.PlaceNextWidget(b.X, b.Y, b.Right, b.Bottom);
        if (!ui.BeginGamePanel("##kiln.conflicts.book", UiPanelStyle.Book)) return;
        try
        {
            var top = d.Head(b, KilnText.T("conflictspage.title"), records.Count > 0 ? KilnText.Plural("conflictspage.overlaps", records.Count) : null,
                records.Count > 0 ? UiTone.Warn : null);
            d.At(b.X + d.U(1), top);
            var open = ui.BeginChild("##kiln.conflicts.body", b.Width - d.U(2), Math.Max(d.U(40), b.Bottom - top - d.U(24)), UiChildFlags.NavFlattened,
                UiWindowFlags.NoScrollbar | UiWindowFlags.NoBackground);
            try
            {
                if (open) Body(d, records);
            }
            finally
            {
                ui.EndChild();
            }
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    private void Body(SystemDraw d, IReadOnlyList<GateRecord> records)
    {
        var ui = d.Ui;
        var c = ui.Cursor;
        var top = c.WindowY - c.ScrollY;
        float x0 = c.WindowX + d.U(31), x1 = c.WindowX + c.WindowWidth - d.U(31);
        var view0 = c.WindowY;
        var view1 = c.WindowY + c.WindowHeight;
        var y = d.Divider(x0, x1, top, KilnText.T("conflictspage.gate"));
        y += d.U(2) + d.Paragraph(x0, y + d.U(2), x1 - x0, KilnText.T("conflictspage.intro"), GameTextStyle.UiBody, 24, UiToken.Sub, maxLines: 3,
            lineGap: 1.36f) + d.U(26);
        if (records.Count == 0)
        {
            var words = _records is null ? KilnText.T("conflictspage.reading")
                : _unavailable ? KilnText.T("conflictspage.unavailable") : KilnText.T("conflictspage.none");
            d.Badge(x0 + d.BadgeWidth(words), y + d.U(16), words, _unavailable ? UiTone.Neutral : UiTone.Ok);
            y += d.U(48);
        }
        for (var i = 0; i < records.Count; i++)
            y = Card(d, records[i], i, x0, x1, y, view0, view1) + d.U(14);
        if (records.Count > 0)
        {
            y = d.Divider(x0, x1, y + d.U(15), KilnText.T("conflictspage.effective"));
            y = d.Pair(x0, x1, y, KilnText.T("conflictspage.records"), records.Count.ToString(System.Globalization.CultureInfo.CurrentCulture));
            y = d.Pair(x0, x1, y, KilnText.T("conflictspage.resolution"), KilnText.T("conflictspage.by_order"));
        }
        d.At(x0, y + d.U(24));
        ui.Selectable("##kiln.conflicts.end", false, 1, 1, UiSelectableFlags.Disabled);
        var after = ui.Cursor;
        d.ScrollRail(c.WindowX + c.WindowWidth - d.U(12), c.WindowY + d.U(6), c.WindowY + c.WindowHeight - d.U(6), after.ScrollY, after.ScrollMaxY);
    }

    // style.css .gatecard: the record's icon, its area in capitals, its name, the mods; a chevron
    private float Card(SystemDraw d, GateRecord r, int i, float x0, float x1, float y, float view0, float view1)
    {
        var h = d.U(138);
        if (i >= _hitIds.Length)
        {
            // the ids of the cards, made once for as many as the list has had (MaxRecords at most)
            var n = Math.Max(i + 1, _hitIds.Length * 2);
            _hitIds = [.. Enumerable.Range(0, n).Select(k => "##kiln.conflicts.r" + k)];
            _focusKeys = [.. Enumerable.Range(0, n).Select(k => "conflicts:" + k)];
        }
        var key = _focusKeys[i];
        var focusNow = d.Ctx.WantsFocus(key) || (i == _chosen && d.Ctx.WantsDefaultFocus());
        var (clicked, item) = d.Hit(_hitIds[i], x0, y, x1, y + h, focusNow);
        if (item.Focused)
        {
            d.Ctx.Focused(key);
            if (_chosen != i)
            {
                _chosen = i;
                UiGameLook.PlaySound(UiSound.Focus);
            }
        }
        if (clicked && _chosen != i)
        {
            _chosen = i;
            UiGameLook.PlaySound(UiSound.Pane);
        }
        if (y + h < view0 || y > view1) return y + h;
        var chosen = i == _chosen;
        var focusFill = d.Kit.Tile(x0, y, x1, y + h, chosen, item);  // UiKit's boxed record tile (mods draw the same)
        float ix = x0 + d.U(19), iy = y + (h - d.U(60)) / 2;
        d.Rect(ix, iy, ix + d.U(58), iy + d.U(60), d.C(UiToken.Field));
        d.Rect(ix, iy, ix + d.U(58), iy + d.U(60), d.C(UiToken.FieldEdge), d.U(1));
        d.IconOr(r.Live ? "icons.genericIcons.settings" : "icons.genericIcons.protectionShield", ix + d.U(13), iy + d.U(14), d.U(32),
            d.C(focusFill ? UiToken.FocusInk : UiToken.Trim, 0.9f));
        var tx = ix + d.U(58) + d.U(18);
        var room = x1 - d.U(48) - tx;
        var ink = focusFill ? UiToken.FocusInk : UiToken.Ink;
        var sub = focusFill ? UiToken.FocusSub : UiToken.Sub;
        var ch = d.Line(GameTextStyle.UiCaption, 16);
        var th = d.Line(GameTextStyle.UiSubsection, 28);
        var sh = d.Line(GameTextStyle.UiSecondary, 18);
        var ty = y + (h - (ch + d.U(6) + th + d.U(6) + sh)) / 2;
        d.Text(tx, ty, d.Fit(r.Area.ToUpper(System.Globalization.CultureInfo.CurrentCulture), GameTextStyle.UiCaption, 16, room), GameTextStyle.UiCaption, 16,
            focusFill ? UiToken.FocusSub : UiToken.CaptionGold);
        ty += ch + d.U(6);
        d.Text(tx, ty, d.Fit(r.Title, GameTextStyle.UiSubsection, 28, room), GameTextStyle.UiSubsection, 28, ink);
        ty += th + d.U(6);
        d.Text(tx, ty, d.Fit(r.ModsLine, GameTextStyle.UiSecondary, 18, room), GameTextStyle.UiSecondary, 18, sub);
        var (_, chev) = d.Measure("›", GameTextStyle.UiSubsection, 29);
        d.Text(x1 - d.U(22), y + (h - chev) / 2, "›", GameTextStyle.UiSubsection, 29, focusFill ? UiToken.FocusInk : UiToken.Trim, TextAlign.Center);
        return y + h;
    }

    // ---- the inspector: the change history ----

    private void DrawInfo(SystemDraw d, PageRect r, GateRecord? rec, int count)
    {
        var ui = d.Ui;
        ui.PlaceNextWidget(r.X, r.Y, r.Right, r.Bottom);
        if (!ui.BeginGamePanel("##kiln.conflicts.info", UiPanelStyle.Framed)) return;
        try
        {
            InfoBody(d, r, rec);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    private void InfoBody(SystemDraw d, PageRect r, GateRecord? rec)
    {
        var ui = d.Ui;
        float x0 = r.X + d.U(35), x1 = r.Right - d.U(35);
        var buttonTop = d.FootBottom(r) - d.U(49);
        if (rec is null)
        {
            var y0 = d.InfoTop(r, "icons.genericIcons.protectionShield", KilnText.T("conflictspage.history"), KilnText.T("conflictspage.none_title"));
            d.Paragraph(x0, y0, x1 - x0, KilnText.T("conflictspage.none_text"), GameTextStyle.UiBody, 24, UiToken.Sub, maxLines: 6, lineGap: 1.36f);
            return;
        }
        var caption = KilnText.T("conflictspage.history");
        var line = rec.Live ? KilnText.Plural("conflictspage.holders", rec.Changes.Count, ("area", rec.Area))
            : KilnText.Plural("conflictspage.changes", rec.ModChanges, ("area", rec.Area));
        // A short inspector scrolls the history above the fixed button. Keep the familiar full-size layout
        // where its divider, a change, the explanation and any raw details all fit.
        var top = d.InfoBodyTop(r, caption, rec.Title, true);
        var intro = d.Kit.ParagraphHeight(line, GameTextStyle.UiBody, 24, x1 - x0, 2, 1.36f);
        var captionH = d.Line(GameTextStyle.UiCaption, 16);
        var divider = d.U(16 + 10) + captionH;
        var change = captionH + d.U(11 + 4 + 34) + d.Line(GameTextStyle.UiListName, 27) + d.Line(GameTextStyle.UiBody, 24);
        var rawHeight = _raw ? d.U(6) + 1.3f * d.Measure("Ag", GameTextStyle.UiSecondary, 16).H *
            (1 + Math.Min(3, d.Wrap(rec.Detail, GameTextStyle.UiSecondary, 16, x1 - x0).Length)) : 0;
        var rawTop = buttonTop - d.U(15) - rawHeight;
        var scroll = top + intro + d.U(12 + SystemDraw.InfoSectionGap + 20 + 60) + divider + change > rawTop;
        var y = d.InfoTop(r, "icons.genericIcons.protectionShield", caption, rec.Title, !scroll);
        if (scroll) y = d.Kit.BeginBody("##kiln.conflicts.history", x0, x1, y, buttonTop - d.U(12)).Top;
        try
        {
            y += d.Paragraph(x0, y, x1 - x0, line, GameTextStyle.UiBody, 24, UiToken.Sub, maxLines: 2, lineGap: 1.36f) + d.U(12 + SystemDraw.InfoSectionGap);
            y = d.Divider(x0, x1, y, KilnText.T(rec.Live ? "conflictspage.holding" : "conflictspage.order"));
            y = Timeline(d, rec, x0, x1, y + d.U(20), scroll ? null : rawTop - d.U(60));
            // The Effective badge explains load order. Only a live or unchanged value needs a separate explanation.
            if (rec.Live || rec.Winner is null)
                y += d.U(4) + d.Paragraph(x0, y + d.U(4), x1 - x0, rec.Why, GameTextStyle.UiSecondary, 19, UiToken.Sub, maxLines: 2);
            if (_raw)
            {
                var start = y = scroll ? y : rawTop;
                y += d.Paragraph(x0, y, x1 - x0, rec.Raw, GameTextStyle.UiSecondary, 16, UiToken.Muted, maxLines: scroll ? int.MaxValue : 1) + d.U(4);
                if (rec.Detail.Length > 0)
                    y += d.Paragraph(x0, y, x1 - x0, rec.Detail, GameTextStyle.UiSecondary, 16, UiToken.Muted, maxLines: scroll ? int.MaxValue : 3);
                if (scroll) HistoryStop(d, "##kiln.conflicts.detail", x0, start, x1, y);
            }
        }
        finally
        {
            if (scroll) d.Kit.EndBody(y);
        }
        d.At(x0, buttonTop);
        var words = KilnText.T(_raw ? "conflictspage.hide_raw" : "conflictspage.show_raw");
        var label = d.Fit(words, GameTextStyle.UiButton, 0, x1 - x0 - d.U(2 * UiKit.ButtonPadUnits));
        if (ui.ActionButton(label + "###kiln.conflicts.raw", UiButtonKind.Secondary))
        {
            _raw = !_raw;
            UiGameLook.PlaySound(UiSound.Toggle);
        }
        if (label != words && (ui.LastWidget.Hovered || (ui.LastWidget.Focused && d.Ctx.NavVisible))) d.Tip(x0, buttonTop, words, r.Right);
    }

    // Give the arrows and d-pad a way to bring each entry into view, including the raw text below it.
    private static void HistoryStop(SystemDraw d, string id, float x0, float y, float x1, float end)
    {
        if (d.Hit(id, x0, y, x1, end).Item.Focused) d.Focus(x0, y, x1, end);
    }

    // style.css .history: a rule down the left with a diamond per change; earlier changes over the effective one
    private static float Timeline(SystemDraw d, GateRecord rec, float x0, float x1, float y, float? bottom)
    {
        var lineX = x0 + d.U(7);
        var tx = x0 + d.U(32);
        var start = y;
        var ch = d.Line(GameTextStyle.UiCaption, 16);
        var nh = d.Line(GameTextStyle.UiListName, 27);
        var vh = d.Line(GameTextStyle.UiBody, 24);
        var marks = new List<float>(rec.Changes.Count);
        for (var i = 0; i < rec.Changes.Count; i++)
        {
            var c = rec.Changes[i];
            var itemH = d.U(8) + ch + d.U(8) + nh + (c.Value.Length > 0 ? d.U(4) + vh : 0) + d.U(34);
            if (y + itemH > bottom && i < rec.Changes.Count - 1)
            {
                var more = KilnText.Plural("conflictspage.more", rec.Changes.Count - i);
                d.Text(tx, y, more, GameTextStyle.UiSecondary, 18, UiToken.Muted);
                y += d.U(30);
                break;
            }
            marks.Add(y + d.U(10));
            var iy = y;
            if (c.Effective) d.Badge(tx + d.BadgeWidth(KilnText.T("conflictspage.effective_badge")), iy + ch / 2 + d.U(2),
                KilnText.T("conflictspage.effective_badge"), UiTone.Ok);
            else
                d.Text(tx, iy, KilnText.T(rec.Live ? "conflictspage.holds" : c.BeforeKiln ? "conflictspage.before_kiln"
                        : i == rec.Changes.Count - 1 && rec.Winner is null ? "conflictspage.last" : "conflictspage.earlier")
                    .ToUpper(System.Globalization.CultureInfo.CurrentCulture), GameTextStyle.UiCaption, 16, UiToken.CaptionGold);
            iy += ch + d.U(c.Effective ? 11 : 8);
            d.Text(tx, iy, d.Fit(c.Who, GameTextStyle.UiListName, 27, x1 - tx), GameTextStyle.UiListName, 27);
            iy += nh;
            if (c.Value.Length > 0)
            {
                iy += d.U(4);
                d.Text(tx, iy, d.Fit(c.Value, GameTextStyle.UiBody, 24, x1 - tx), GameTextStyle.UiBody, 24, UiToken.Sub);
                iy += vh;
            }
            if (bottom is null) HistoryStop(d, "##kiln.conflicts.change." + i, x0, y, x1, iy);
            y = iy + d.U(34);
        }
        if (marks.Count > 0) d.Rect(lineX - d.U(0.5f), start, lineX + d.U(0.5f), y - d.U(16), d.C(UiToken.Trim, 0.55f));
        foreach (var my in marks) d.Diamond(lineX, my, d.U(9), d.C(UiToken.Trim, 0.85f));
        return y;
    }
}
