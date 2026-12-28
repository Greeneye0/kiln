// SPDX-License-Identifier: MIT
// The Kiln shell's HUD page (the player's HUD editor, after Keys on the rail; listed only while the game is in a world): every
// piece of the HUD Kiln can arrange, as one list: the game's own parts, mods' HUD panels (a group a mod) and the shared line
// boxes, under the player's saved layouts (PageHud.Layouts.cs), each with its state (moved, scaled, hidden) and, for the one chosen, Hide / Show and Reset in the inspector beside the
// list; Reset all, and the main action Arrange on screen, which leaves the menu and opens the arrange mode over the live HUD
// (HudArrange.cs). What is not available here (the overlay, a mod's editor holding the lease, the game's parts on this game
// build, the pause menu) is said in plain words over the list. Hide, Show and Reset take effect at once, through a short
// lease of Kiln's own (HudQuickEdit); "Another HUD editor is open" when a mod's editor holds it. The model is HudEditorModel.cs
// and PageHudModel.cs; the page only reads Hud.Panels and draws. Without kiln.ui.widgets a note shows instead
// (ShellLegacyPages). Render thread only.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

namespace Kiln;

internal static partial class KilnShell
{
    static partial void HudPage(ref IKilnPage? page) => page = new PageHud();
}

/// <summary>What the page reads once a frame: the entries, the facts of availability, and (when read live) the panel snapshots
/// those entries came from.</summary>
internal readonly record struct HudPageData(IReadOnlyList<HudEntry> Entries, HudInputs Inputs, IReadOnlyList<HudPanelSnapshot>? Panels = null);

/// <summary>The HUD page.</summary>
internal sealed partial class PageHud : IKilnPage
{
    /// <summary>Whether HUD is on the rail: the game is in a world (there is no HUD to arrange elsewhere). Tests set it.</summary>
    internal static Func<bool> Listed = static () => Client.InGame;

    /// <summary>What the page reads (tests and the UI preview give their own).</summary>
    internal static Func<HudPageData> Read = ReadLive;

    /// <summary>A short lease for one change (tests and the UI preview give their own).</summary>
    internal static Func<IHudLease?> BeginLease = static () =>
    {
        var lease = KilnLease.Begin();
        lease?.Use(Hud.Panels);
        return lease;
    };

    /// <summary>"Arrange on screen" (tests and the UI preview give their own).</summary>
    internal static Func<HudOpenResult> Arrange = static () => HudArrange.Open();

    /// <summary>The focus key of the list the shell remembers.</summary>
    internal const string FocusList = "hud.list";

    private const float ListLeft = 24, ListRight = 21, FootH = 60, NoteGap = 8, NoteSize = 17;
    private const float InfoX = 35;

    private readonly SystemDraw _d = new();
    private readonly UiScrollList _list = new();
    private string? _chosen, _listed;
    private bool _focusRow, _canArrange, _canToggle;  // what the last frame offered (the hints are asked after the page drew)
    private string _status = "";
    private UiTone _statusTone = UiTone.Warn;
    private long _statusAt;
    private const long StatusMs = 8000;

    public ShellSection Section => ShellSection.Hud;

    public int Badge => 0;

    private static IKilnPage Legacy => ShellLegacyPages.For(ShellSection.Hud);

    // ---- what the page reads ----

    private static HudPageData ReadLive()
    {
        var parts = GameHudParts.Available(out var why, wantRead: true);
        IReadOnlyList<GameHudPartInfo> infos = parts ? GameHudParts.Read() : [];
        var panels = Hud.Panels;
        var entries = HudEntries.Build(panels, infos);
        var server = ModsBackend.Current?.Side == ModSide.Server;
        var inputs = new HudInputs(Hud.Available, server, UiNative.DrawingOffReason ?? "", Client.InGame, Ui.Screens.Current.Kind, parts, why,
            GameHudParts.ScaleAvailable, Hud.IsArranging, HudPanels.ArrangingByKiln);
        return new HudPageData(entries, inputs, panels);
    }

    // ---- the shell's calls ----

    public void Draw(UiDraw ui, ShellPageContext ctx)
    {
        if (!UiWidgets.Available)
        {
            Legacy.Draw(ui, ctx);
            return;
        }
        var d = _d.Begin(ui, ctx);
        _bars?.Sync();
        var data = Read();
        data = data with { Inputs = data.Inputs with { BarsDraft = Bars.Dirty } };
        var avail = PageHudModel.Assess(data.Inputs);
        var groups = HudList.Groups(data.Entries);
        var flat = HudList.Flat(groups);
        if (_chosen is not null && IsLayoutKey(_chosen) && !LayoutRowExists(_chosen)) _chosen = LayoutNowKey;  // removed by a mod
        if (_chosen is null || (!IsBarKey(_chosen) && !IsLayoutKey(_chosen) && flat.All(e => e.Key != _chosen))) _chosen = flat.FirstOrDefault(e => e.Editable)?.Key ?? flat.FirstOrDefault()?.Key ?? BarKeys[0];
        if (ctx.WantsFocus(FocusList) || ctx.WantsDefaultFocus()) _focusRow = true;
        var chosen = flat.FirstOrDefault(e => e.Key == _chosen);
        _canArrange = avail.CanArrange;
        _canToggle = chosen is not null ? PageHudModel.CanToggle(chosen, avail) : BarOf(_chosen) is not null && PageHudModel.CanEditBars(data.Inputs, avail) && Bars.Support.Bars;

        var split = SystemSplit.Of(ctx.Content, d.S);
        DrawBook(d, ctx, split.Book, groups, flat, avail, data);
        if (IsLayoutKey(_chosen)) DrawLayoutInfo(d, split.Info, _chosen!, avail);
        else if (IsBarKey(_chosen)) DrawBarsInfo(d, ctx, split.Info, _chosen!, avail, data);
        else DrawInfo(d, ctx, split.Info, chosen, flat, avail);
        HotKeys(ui, ctx, chosen, avail);
    }

    // The colour picker, a pasted layout, then the question about unsaved changes to the bars, are the page's own layers for Back to close.
    public bool Back(ShellPageContext ctx)
    {
        if (!UiWidgets.Available) return Legacy.Back(ctx);
        if (_pick is not null)
        {
            _pick = null;
            return true;
        }
        if (_pasted is not null)
        {
            ForgetLayoutEdit();
            return true;
        }
        if (_bars is { Dirty: true })
        {
            AskDiscardBars();
            return true;
        }
        return false;
    }

    public void Hints(ShellHintList hints, ShellPageContext ctx)
    {
        if (!UiWidgets.Available)
        {
            Legacy.Hints(hints, ctx);
            return;
        }
        hints.Add(ShellHintAction.Alt, KilnText.T("hudpage.hint.hide"), "H", disabled: !_canToggle);
        hints.Add(ShellHintAction.Search, KilnText.T("hudpage.hint.arrange"), "A", disabled: !_canArrange);
    }

    public bool Open(string target, ShellPageContext ctx) => false;

    // Leaving the page (another section, the menu closing) drops what was not applied: the lease is let go and the saved bars come back.
    public void Hidden()
    {
        _status = "";
        _pick = null;
        ForgetLayoutEdit();
        WithdrawConfirm();
        _bars?.Discard();
    }

    // H / X: hide or show the chosen entry; A / Y: Arrange on screen. Letters and buttons the shell hands the page only while no
    // text field has the keyboard and no confirmation is up.
    private void HotKeys(UiDraw ui, ShellPageContext ctx, HudEntry? chosen, HudAvailability avail)
    {
        if (ctx.ModalUp) return;
        if (chosen is not null && PageHudModel.CanToggle(chosen, avail) && (ctx.Letter('H') || ui.KeyPressed(UiKey.GamepadX))) Edit(chosen, PageHudModel.ToggleHidden);
        else if (chosen is null && _canToggle && BarOf(_chosen) is { } bar && (ctx.Letter('H') || ui.KeyPressed(UiKey.GamepadX)))
            ChangeBars(l => BarsOps.SetHidden(l, bar, l.Of(bar).Hidden != true));
        if (avail.CanArrange && (ctx.Letter('A') || ui.KeyPressed(UiKey.GamepadY))) StartArranging(ctx);
    }

    // ---- actions ----

    private void Edit(HudEntry e, Func<HudEntry, Func<IHudLease?>, HudEditResult> edit) => Say(edit(e, BeginLease));

    private void Say(HudEditResult r)
    {
        switch (r)
        {
            case HudEditResult.Busy: Note(KilnText.T("hudpage.status.busy"), UiTone.Warn); break;
            case HudEditResult.Failed: Note(KilnText.T("hudpage.status.failed"), UiTone.Warn); break;
            default: _status = ""; UiGameLook.PlaySound(UiSound.Toggle); break;
        }
    }

    private void Note(string text, UiTone tone)
    {
        (_status, _statusTone, _statusAt) = (text, tone, Environment.TickCount64);
    }

    private void StartArranging(ShellPageContext ctx)
    {
        switch (Arrange())
        {
            case HudOpenResult.Opened:
                ctx.Close();  // the menu goes, the arrange mode is over the play view
                break;
            case var other:
                Note(HudArrange.Words(other), UiTone.Warn);
                break;
        }
    }

    // ---- the list book ----

    private void DrawBook(SystemDraw d, ShellPageContext ctx, PageRect r, IReadOnlyList<HudGroup> groups, IReadOnlyList<HudEntry> flat,
        HudAvailability avail, HudPageData data)
    {
        var ui = d.Ui;
        d.At(r.X, r.Y);
        if (!ui.BeginGamePanel("##kiln.hud.book", UiPanelStyle.Book, r.Width / d.S, r.Height / d.S)) return;
        try
        {
            var (total, edited, _) = PageHudModel.Counts(flat);
            var counter = edited > 0 ? KilnText.Plural("hudpage.edited", edited) : total > 0 ? KilnText.Plural("hudpage.entries", total) : null;
            var top = d.Head(r, KilnText.T("shell.sections.hud"), counter, edited > 0 ? UiTone.Info : null);
            float x0 = r.X + d.U(ListLeft + 7), x1 = r.Right - d.U(ListRight + 7);
            var y = top + d.U(4);
            // what is not available, and why, in the words of the player's way out
            foreach (var note in avail.Notes) y = DrawNote(d, note, x0, x1, y);
            var area = new PageRect(r.X + d.U(ListLeft), y + d.U(NoteGap), r.Width - d.U(ListLeft + ListRight), Math.Max(0, r.Bottom - y - d.U(NoteGap + FootH)));
            d.At(area.X, area.Y);
            if (ui.BeginChild("##kiln.hud.rows", area.Width, area.Height, UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse))
            {
                // the list always includes the Player bars group even when no game parts or mod panels are registered
                Rows(d, ctx, groups, flat);
            }
            ui.EndChild();
            d.Kit.BookFoot(new UiRect(r.X + d.U(30), r.Bottom - d.U(FootH), r.Width - d.U(60), d.U(FootH)), null);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    // One line of what is (not) available: its mark in its tone, the words, wrapped; answers where the next starts.
    private static float DrawNote(SystemDraw d, HudNote n, float x0, float x1, float y)
    {
        var text = NoteText(n);
        var tone = n.Tone == UiTone.Warn ? UiToken.Warn : UiToken.Info;
        d.Diamond(x0 + d.U(6), y + d.Line(GameTextStyle.UiSecondary, NoteSize) / 2, d.U(9), d.C(tone));
        return y + d.Paragraph(x0 + d.U(20), y, x1 - x0 - d.U(20), text, GameTextStyle.UiSecondary, NoteSize, tone, maxLines: 4, lineGap: 1.2f) + d.U(NoteGap);
    }

    /// <summary>The words of an availability note, in the player's language (the key's name where it tells how to start from play).</summary>
    internal static string NoteText(HudNote n) => n.Reason switch
    {
        HudReason.OverlayOff => n.Detail.Length > 0 ? KilnText.T("hudpage.note.overlay_why", ("why", n.Detail)) : KilnText.T("hudpage.note.overlay"),
        HudReason.Server => KilnText.T("hudpage.note.server"),
        HudReason.NoWorld => KilnText.T("hudpage.note.noworld"),
        HudReason.PartsUnavailable => n.Detail.Length > 0 ? KilnText.T("hudpage.note.parts", ("why", n.Detail)) : KilnText.T("hudpage.note.parts_plain"),
        HudReason.ScaleUnavailable => KilnText.T("hudpage.note.scale"),
        HudReason.PausedMenu => KilnText.T("hudpage.note.paused", ("how", HowToStart())),
        HudReason.OtherScreen => KilnText.T("hudpage.note.other", ("how", HowToStart())),
        HudReason.EditorBusy => KilnText.T("hudpage.note.busy"),
        HudReason.BarsPending => KilnText.T("hudpage.note.bars_pending"),
        _ => "",
    };

    /// <summary>How to start the arrange mode from play: press its key, or give it one on the Keys page first.</summary>
    internal static string HowToStart() => HudArrange.KeyName() is { Length: > 0 } key
        ? KilnText.T("hudpage.how.key", ("key", key))
        : KilnText.T("hudpage.how.unbound");

    private void Rows(SystemDraw d, ShellPageContext ctx, IReadOnlyList<HudGroup> groups, IReadOnlyList<HudEntry> flat)
    {
        var ui = d.Ui;
        // one list of captions and entries: a caption row for each group, then its entries; the player's bars are a group of their
        // own after the game's parts (they are drawn by the game's HUD, but are not parts of Hud.Panels)
        var rows = new List<(HudGroup? Group, HudEntry? Entry, string? Bar)>(flat.Count + groups.Count + BarKeys.Length + 1);
        var captions = new List<int>(groups.Count + 1);
        var barsAdded = false;
        // the layouts first: they are the whole arrangement, what follows are its pieces
        captions.Add(0);
        rows.Add((null, null, LayoutCaptionKey));
        rows.Add((null, null, LayoutNowKey));
        var layouts = UiLayoutStore.All();
        foreach (var l in layouts) rows.Add((null, null, LayoutKey(l.Name)));
        var used = layouts.Count > 0 ? UiLayoutUndo.Get().Used : null;
        void AddBars()
        {
            barsAdded = true;
            captions.Add(rows.Count);
            rows.Add((null, null, BarCaptionKey));
            foreach (var k in BarKeys) rows.Add((null, null, k));
        }
        foreach (var g in groups)
        {
            if (!barsAdded && g.Kind != HudGroupKind.Game) AddBars();
            captions.Add(rows.Count);
            rows.Add((g, null, null));
            foreach (var e in g.Entries) rows.Add((null, e, null));
        }
        if (!barsAdded) AddBars();
        _list.SetCaptions(captions);
        var selected = rows.FindIndex(r => r.Entry is { } e && e.Key == _chosen || r.Bar is { } b && b == _chosen);
        _list.Selected = selected;
        if (_focusRow || _chosen != _listed) _list.Reveal();
        if (!_list.Begin(ui, "kiln.hud.list", rows.Count, d.T.Metric(UiMetric.LibraryRow))) return;
        var focused = false;
        var layout = Bars.Layout;
        var support = Bars.Support;
        foreach (var i in _list.Visible)
        {
            if ((uint)i >= (uint)rows.Count) break;
            var (group, entry, bar) = rows[i];
            if (group is not null)
            {
                ui.ListCaption(HudNames.Of(group), group.Entries.Count.ToString(System.Globalization.CultureInfo.CurrentCulture));
                continue;
            }
            if (bar == LayoutCaptionKey)
            {
                ui.ListCaption(KilnText.T("hudlayouts.group"), layouts.Count > 0 ? layouts.Count.ToString(System.Globalization.CultureInfo.CurrentCulture) : "");
                continue;
            }
            if (bar == BarCaptionKey)
            {
                ui.ListCaption(KilnText.T("hudbars.group"), BarKeys.Length.ToString(System.Globalization.CultureInfo.CurrentCulture));
                continue;
            }
            if (bar is not null)
            {
                if (_focusRow && i == _list.Selected)
                {
                    ui.FocusKeyboardHere();
                    _focusRow = false;
                }
                if (ui.ListRow("##kiln.hud.r" + bar, IsLayoutKey(bar) ? LayoutRowOf(bar, used) : BarRowOf(bar, layout, support), new UiWidgetOptions { Selected = i == _list.Selected }))
                    _list.Selected = i;
                if (ui.LastWidget.Focused) focused = true;
                continue;
            }
            var e = entry!;
            if (_focusRow && i == _list.Selected)
            {
                ui.FocusKeyboardHere();
                _focusRow = false;
            }
            if (ui.ListRow("##kiln.hud.r" + e.Key, RowOf(e), new UiWidgetOptions { Selected = i == _list.Selected, Disabled = !e.HasRect && !e.Editable }))
                _list.Selected = i;
            if (ui.LastWidget.Focused) focused = true;
        }
        _list.End();
        if (_list.Selected >= 0 && _list.Selected < rows.Count)
        {
            var now = rows[_list.Selected];
            if (now.Entry is { } ne) _chosen = ne.Key;
            else if (now.Bar is { } nb && nb is not (BarCaptionKey or LayoutCaptionKey)) _chosen = nb;
        }
        _listed = _chosen;
        if (focused || _list.Focused) ctx.Focused(FocusList);
    }

    /// <summary>A list row: the entry's name, its state in words (moved, scaled, hidden) or why it has no rectangle, a badge for
    /// hidden. <paramref name="size"/>: the size in units the row's name is drawn at.</summary>
    internal static UiRowContent RowOf(HudEntry e, bool badge = true, UiKit? kit = null, float width = 0, float size = SmallRowText)
    {
        // No icon slot (an empty grey square): a row with no picture is one line (SmallIcon). The page puts the state in the row's
        // right text and hidden in a badge; the panel's narrow list (a kit and a width) has neither room, so the state follows
        // the name in the title, ending in "…" where the row runs out.
        string Cut(string text) => kit is not null && width > 0 ? kit.Fit(text, GameTextStyle.UiControl, size * TextScale(kit), width) : text;
        var name = HudNames.Of(e);
        string? state;
        if (!e.HasRect && e.Why != HudNoRect.NotMeasured && !HudEntries.Edited(e)) state = HudNames.Why(e.Why);
        else
        {
            var kinds = HudEntries.Badges(e).Where(b => !badge || b != HudBadgeKind.Hidden).Select(b => HudNames.Badge(b, e)).ToList();
            state = !e.HasRect && e.Why == HudNoRect.NotMeasured ? HudNames.Why(e.Why) : kinds.Count > 0 ? string.Join(", ", kinds) : null;
        }
        if (badge)
            return new UiRowContent
            {
                Title = name, Trailing = state, SmallIcon = true,
                Badge = e.Layout.Hidden && (e.HasRect || e.Editable) ? HudNames.Badge(HudBadgeKind.Hidden, e) : null, Tone = UiTone.Warn,
            };
        return new UiRowContent { Title = Cut(state is null ? name : name + " · " + state), SmallIcon = true };
    }

    /// <summary>A small row's name (<see cref="UiRowContent.SmallIcon"/>) in units: the control style at this size (native
    /// widgets_list.cpp's kSmallText), or at the style's own where a token override makes it smaller.</summary>
    internal const float SmallRowText = 21;

    // the player's text scale: a widget's text has it, a size given to the kit does not
    internal static float TextScale(UiKit kit) => kit.Tokens.TextScale > 0 ? kit.Tokens.TextScale : 1;

    // ---- the inspector ----

    private void DrawInfo(SystemDraw d, ShellPageContext ctx, PageRect r, HudEntry? e, IReadOnlyList<HudEntry> flat, HudAvailability avail)
    {
        var ui = d.Ui;
        d.At(r.X, r.Y);
        if (!ui.BeginGamePanel("##kiln.hud.info", UiPanelStyle.Framed, r.Width / d.S, r.Height / d.S)) return;
        try
        {
            InfoBody(d, ctx, r, e, flat, avail);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    private void InfoBody(SystemDraw d, ShellPageContext ctx, PageRect r, HudEntry? e, IReadOnlyList<HudEntry> flat, HudAvailability avail)
    {
        var ui = d.Ui;
        var k = d.Kit;
        float x0 = r.X + d.U(InfoX), x1 = r.Right - d.U(InfoX);
        var foot = d.FootBottom(r);
        var heading = e is null ? KilnText.T("hudpage.none_title") : HudNames.Of(e);
        var y = d.InfoTop(r, "icons.statusIcons.location", KilnText.T("hudpage.info.caption"), heading);
        if (e is null)
        {
            d.Paragraph(x0, y, x1 - x0, KilnText.T("hudpage.none_text"), GameTextStyle.UiBody, 24, UiToken.Sub, maxLines: 6, lineGap: 1.36f);
        }
        else
        {
            y += d.Paragraph(x0, y, x1 - x0, Whose(e), GameTextStyle.UiBody, 24, UiToken.Sub, maxLines: 2, lineGap: 1.36f) + d.U(12 + SystemDraw.InfoSectionGap);
            y = d.Divider(x0, x1, y, KilnText.T("hudpage.info.state"));
            if (e.HasRect || e.Editable)
            {
                y = d.Pair(x0, x1, y, KilnText.T("hudpage.pair.place"), HudEntries.Moved(e) ? KilnText.T("hudpage.val.moved") : KilnText.T("hudpage.val.default"));
                y = d.Pair(x0, x1, y, KilnText.T("hudpage.pair.size"),
                    !e.Resizable ? KilnText.T("hudpage.val.fixed") : HudEntries.Scaled(e) ? "x" + HudEntries.ScaleText(e.Layout.Scale) : KilnText.T("hudpage.val.default"));
                y = d.Pair(x0, x1, y, KilnText.T("hudpage.pair.play"), e.Layout.Hidden ? KilnText.T("hudpage.val.hidden") : KilnText.T("hudpage.val.shown"),
                    e.Layout.Hidden ? UiToken.Warn : UiToken.Ink);
            }
            else y += d.Paragraph(x0, y, x1 - x0, HudNames.Why(e.Why), GameTextStyle.UiSecondary, 19, UiToken.Muted, maxLines: 3) + d.U(8);
            if (HudList.IsInner(e) && e.Part is { } part && GameHudPartsPlan.ParentOf(part) is { } outer)
                y += d.Paragraph(x0, y + d.U(6), x1 - x0, KilnText.T("hudpage.inner", ("outer", HudNames.Part(outer))), GameTextStyle.UiSecondary, 19, UiToken.Sub, maxLines: 3) + d.U(8);
        }
        // the status of the last click (another editor open, a change that did not go through)
        if (_status.Length > 0 && Environment.TickCount64 - _statusAt > StatusMs) _status = "";
        // the foot: two rows of buttons (or three when a long translation would make Arrange on screen and Reset all collide)
        var big = k.ButtonHeight();
        var small = k.ButtonHeight(compact: true);
        var arrange = KilnText.T("hudpage.arrange");
        var resetAll = KilnText.T("hudpage.reset_all");
        var (aw, _) = k.ButtonSize(arrange);
        var (aw2, _) = k.ButtonSize(resetAll, compact: true);
        var resetBeside = ButtonsFit(aw, aw2, d.U(14), x1 - x0);
        var row2 = foot - big;
        var row1 = row2 - d.U(12) - small;
        var topRow = resetBeside ? row1 : row1 - d.U(10) - small;
        if (_status.Length > 0)
        {
            var tone = _statusTone == UiTone.Warn ? UiToken.Warn : UiToken.Info;
            d.Paragraph(x0, topRow - d.U(10) - d.Line(GameTextStyle.UiSecondary, 18) * 2, x1 - x0, _status, GameTextStyle.UiSecondary, 18, tone, maxLines: 2);
        }
        // row 1: Hide / Show and Reset for the chosen entry
        var hideLabel = e is { Layout.Hidden: true } ? KilnText.T("hudpage.show") : KilnText.T("hudpage.hide");
        var (hw, _) = k.ButtonSize(hideLabel, compact: true);
        var canToggle = e is not null && PageHudModel.CanToggle(e, avail);
        var canReset = e is not null && PageHudModel.CanReset(e, avail);
        if (k.ButtonAt(x0, row1, hideLabel + "##kiln.hud.hide", UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, Disabled = !canToggle }) && e is not null)
            Edit(e, PageHudModel.ToggleHidden);
        if (k.ButtonAt(x0 + hw + d.U(12), row1, KilnText.T("hudpage.reset") + "##kiln.hud.reset", UiButtonKind.Secondary,
                new UiWidgetOptions { Compact = true, Disabled = !canReset }) && e is not null)
            Edit(e, PageHudModel.Reset);
        // row 2: Arrange on screen, and Reset all beside it (or on its own row above when labels are too wide to share)
        if (k.ButtonAt(x0, row2, arrange + "##kiln.hud.arrange", UiButtonKind.Primary, new UiWidgetOptions { Disabled = !avail.CanArrange }))
            StartArranging(ctx);
        var canResetAll = PageHudModel.CanResetAll(flat, avail);
        var rx = resetBeside ? x0 + aw + d.U(14) : x0;
        var ry = resetBeside ? row2 + (big - small) / 2 : topRow;
        if (k.ButtonAt(rx, ry, resetAll + "##kiln.hud.resetall", UiButtonKind.Secondary,
                new UiWidgetOptions { Compact = true, Disabled = !canResetAll }))
            Say(PageHudModel.ResetAll(BeginLease));
    }

    /// <summary>Whether two buttons side by side fit inside <paramref name="availableW"/> with <paramref name="gap"/> between
    /// them (pure: tests).</summary>
    internal static bool ButtonsFit(float firstW, float secondW, float gap, float availableW) => firstW + gap + secondW <= availableW;

    private static string Whose(HudEntry e) => e.Kind switch
    {
        HudGroupKind.Game => KilnText.T("hudpage.whose.game"),
        HudGroupKind.Lines => KilnText.T("hudpage.whose.lines"),
        _ => KilnText.T("hudpage.whose.mod", ("mod", e.Owner)),
    };
}
