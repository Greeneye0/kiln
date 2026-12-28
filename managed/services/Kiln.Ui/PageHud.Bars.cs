// SPDX-License-Identifier: MIT
// The HUD page's player bars (PageHud.cs is the page): a group "Player bars" in the list (the health, mana and stamina bars, and
// "Panel and status list"), and for the chosen one an inspector with its place (two steppers: this is the page's choice over the
// arrange mode, see docs/kiln/ui.md), hide switch, place in the order, five colours and, for the panel row, the panel's colour and
// the status list's direction. A colour opens Kiln's own colour picker (UiDraw.ColorPicker, swatches and a saturation / value
// square beside a hue bar: no text field) in the inspector. Every change is a draft the game shows at once as Kiln's own bar
// edits; Apply saves it in the profile's "bars" section, Discard (and leaving the page) puts the saved layout back. The model is
// HudBarsEditor.cs and HudBars.cs; this file draws. Render thread.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

namespace Kiln;

internal sealed partial class PageHud
{
    /// <summary>Where the bars are saved and shown (tests and the UI preview give their own).</summary>
    internal static IBarsBackend BarsBackend = LiveBarsBackend.Instance;

    internal const string BarCaptionKey = "bar:caption";
    internal const string AllKey = "bar:all";
    internal static readonly string[] BarKeys = ["bar:health", "bar:mana", "bar:stamina", AllKey];

    private HudBarsEditor? _bars;
    private (string Key, int Slot)? _pick;  // the colour being picked: the row's key and the slot (-1: the panel's colour)
    private ConfirmRequest? _confirm;

    private void WithdrawConfirm() => Interlocked.Exchange(ref _confirm, null)?.Withdraw();

    // the lease is asked for when the first change is made, not before
    private HudBarsEditor Bars => _bars ??= new HudBarsEditor(BarsBackend, static () => BeginLease());

    /// <summary>The editor of the bars (tests).</summary>
    internal HudBarsEditor BarsEditor => Bars;

    /// <summary>The UI preview: starts the page afresh (a new editor on <see cref="BarsBackend"/>), with a row chosen and, for a colour,
    /// its picker open (<paramref name="pick"/>: the row's key and the slot, -1 for the panel).</summary>
    internal void StartForPreview(string? row, (string Key, int Slot)? pick)
    {
        WithdrawConfirm();
        _bars = null;
        _chosen = row;
        _pick = pick;
    }

    /// <summary>The row key is one of the bar rows (not the caption).</summary>
    internal static bool IsBarKey(string? key) => key is not null && Array.IndexOf(BarKeys, key) >= 0;

    /// <summary>The bar of a row key; null for the panel row or a key that is not a bar's.</summary>
    internal static HudBar? BarOf(string? key) => key switch
    {
        "bar:health" => HudBar.Health,
        "bar:mana" => HudBar.Mana,
        "bar:stamina" => HudBar.Stamina,
        _ => null,
    };

    internal static string BarName(HudBar bar) => KilnText.T("hudbars.name." + BarWord(bar));

    private static string BarWord(HudBar bar) => bar switch { HudBar.Health => "health", HudBar.Mana => "mana", _ => "stamina" };

    internal static string SlotName(BarColorSlot slot) => KilnText.T("hudbars.slot." + slot.ToString().ToLowerInvariant());

    // ---- the list's rows ----

    /// <summary>A row of the player bars group: the name, its state in words, a badge for a hidden bar.</summary>
    internal static UiRowContent BarRowOf(string key, BarsLayout l, BarEditsSupport support)
    {
        var bar = BarOf(key);
        var name = bar is { } b ? BarName(b) : KilnText.T("hudbars.name.all");
        if (bar is not null ? !support.Bars : support is { Bars: false, Panel: false })
            return new UiRowContent { Title = name, Trailing = KilnText.T("hudbars.state.unavailable"), SmallIcon = true };
        var states = new List<string>(3);
        if (bar is { } hb)
        {
            var e = l.Of(hb);
            if (e.X != 0 || e.Y != 0) states.Add(KilnText.T("hudbars.state.moved"));
            if (e.ColorCount > 0) states.Add(KilnText.T("hudbars.state.colors"));
            if (BarsOps.IsReordered(l, hb)) states.Add(KilnText.T("hudbars.state.order"));
            return new UiRowContent
            {
                Title = name, Trailing = states.Count > 0 ? string.Join(", ", states) : null, SmallIcon = true,
                Badge = e.Hidden == true ? KilnText.T("hudpage.badge.hidden") : null, Tone = UiTone.Warn,
            };
        }
        if (l.Panel is not null) states.Add(KilnText.T("hudbars.state.panel"));
        if (l.StatusUp == true) states.Add(KilnText.T("hudbars.state.status_up"));
        return new UiRowContent { Title = name, Trailing = states.Count > 0 ? string.Join(", ", states) : null, SmallIcon = true };
    }

    // ---- edits ----

    private void ChangeBars(Func<BarsLayout, BarsLayout> change)
    {
        var r = Bars.Edit(change);
        if (r == HudEditResult.Done) _status = "";
        else Say(r);
    }

    // Back with unsaved changes (the UI preview asks it directly: the shell's Back key is not simulated there)
    internal ConfirmRequest? AskDiscardBars()
    {
        WithdrawConfirm();
        var q = new ConfirmQuestion(KilnText.T("hudbars.discard_ask.title"), KilnText.T("hudbars.discard_ask.body"),
            KilnText.T("hudbars.discard_ask.keep"), KilnText.T("hudbars.discard_ask.act"), ConfirmTone.Destructive);
        var asked = ConfirmPanel.Ask(q, discard =>
        {
            Volatile.Write(ref _confirm, null);
            if (!discard) return;
            _pick = null;
            Bars.Discard();
        });
        if (asked is not null) Volatile.Write(ref _confirm, asked);
        else Note(KilnText.T("hudbars.status.unsaved"), UiTone.Warn);  // no surface to ask in: the buttons are the way
        return asked;
    }

    // ---- the inspector ----

    private void DrawBarsInfo(SystemDraw d, ShellPageContext ctx, PageRect r, string key, HudAvailability avail, HudPageData data)
    {
        var ui = d.Ui;
        d.At(r.X, r.Y);
        if (!ui.BeginGamePanel("##kiln.hud.info", UiPanelStyle.Framed, r.Width / d.S, r.Height / d.S)) return;
        try
        {
            BarsBody(d, r, key, avail, data);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    private void BarsBody(SystemDraw d, PageRect r, string key, HudAvailability avail, HudPageData data)
    {
        var ui = d.Ui;
        var k = d.Kit;
        var bar = BarOf(key);
        var layout = Bars.Layout;
        var support = Bars.Support;
        var canEdit = PageHudModel.CanEditBars(data.Inputs, avail);
        var ix0 = r.X + d.U(InfoX);
        var ix1 = r.Right - d.U(InfoX);
        var foot = d.FootBottom(r);
        if (_pick is { } p && p.Key != key) _pick = null;  // another row was chosen: its colour picking is over
        var heading = _pick is { } pk ? PickTitle(bar, pk.Slot) : bar is { } hb ? BarName(hb) : KilnText.T("hudbars.name.all");
        var y = d.InfoTop(r, "icons.statusIcons.location", KilnText.T("hudpage.info.caption"), heading);

        // the foot: the status of the last click, then Reset (stacked when a long translation would collide), then Apply and Discard
        if (_status.Length > 0 && Environment.TickCount64 - _statusAt > StatusMs) _status = "";
        var big = k.ButtonHeight();
        var small = k.ButtonHeight(compact: true);
        var resetLabel = bar is not null ? KilnText.T("hudbars.reset_bar") : KilnText.T("hudbars.reset_all");
        var allLabel = KilnText.T("hudbars.reset_all");
        var (rw, _) = k.ButtonSize(resetLabel, compact: true);
        var (aw, _) = k.ButtonSize(allLabel, compact: true);
        var resetBeside = bar is null || ButtonsFit(rw, aw, d.U(12), ix1 - ix0);
        var apply = KilnText.T("hudbars.apply");
        var discard = KilnText.T("hudbars.discard");
        var (pw, _) = k.ButtonSize(apply);
        var (dw2, _) = k.ButtonSize(discard);
        var applyBeside = ButtonsFit(pw, dw2, d.U(14), ix1 - ix0);
        var row2 = foot - big;
        var discardY = applyBeside ? row2 : row2 - d.U(10) - big;
        var row1 = discardY - d.U(12) - small;
        var topRow = resetBeside ? row1 : row1 - d.U(10) - small;
        var bodyBottom = topRow - d.U(12);
        if (_status.Length > 0)
        {
            var tone = _statusTone == UiTone.Warn ? UiToken.Warn : UiToken.Info;
            d.Paragraph(ix0, topRow - d.U(10) - d.Line(GameTextStyle.UiSecondary, 18) * 2, ix1 - ix0, _status, GameTextStyle.UiSecondary, 18, tone, maxLines: 2);
            bodyBottom -= d.Line(GameTextStyle.UiSecondary, 18) * 2 + d.U(8);
        }

        var body = k.BeginBody("kiln.hud.bars.body", ix0, ix1, y, bodyBottom);
        float end;
        if (_pick is { } now) end = PickBody(d, body, bar, now.Slot, layout, support, canEdit);
        else end = bar is { } b ? BarBody(d, body, b, layout, support, canEdit) : AllBody(d, body, layout, support, canEdit);
        k.EndBody(end);

        // row 1: Reset bar / Reset all bars (stacked when labels are too wide to share a row)
        var canReset = canEdit && (bar is { } rb ? support.Bars && BarsOps.IsEdited(layout, rb) : (support.Bars || support.Panel) && !layout.IsEmpty);
        if (k.ButtonAt(ix0, row1, resetLabel + "##kiln.hud.bars.reset", UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, Disabled = !canReset }))
        {
            _pick = null;
            ChangeBars(l => bar is { } b2 ? BarsOps.ResetBar(l, b2) : BarsOps.ResetAll(l));
        }
        if (bar is not null)
        {
            var ax = resetBeside ? ix0 + rw + d.U(12) : ix0;
            var ay = resetBeside ? row1 : topRow;
            if (k.ButtonAt(ax, ay, allLabel + "##kiln.hud.bars.resetall", UiButtonKind.Secondary,
                    new UiWidgetOptions { Compact = true, Disabled = !(canEdit && (support.Bars || support.Panel) && !layout.IsEmpty) }))
            {
                _pick = null;
                ChangeBars(BarsOps.ResetAll);
            }
        }
        // row 2: Apply and Discard
        var dirty = Bars.Dirty;
        if (k.ButtonAt(ix0, row2, apply + "##kiln.hud.bars.apply", UiButtonKind.Primary, new UiWidgetOptions { Disabled = !dirty }))
        {
            _pick = null;
            WithdrawConfirm();
            if (Bars.Apply()) UiGameLook.PlaySound(UiSound.Toggle);
            else Note(KilnText.T("hudpage.status.failed"), UiTone.Warn);
        }
        var dx2 = applyBeside ? ix0 + pw + d.U(14) : ix0;
        if (k.ButtonAt(dx2, discardY, discard + "##kiln.hud.bars.discard", UiButtonKind.Secondary,
                new UiWidgetOptions { Disabled = !dirty }))
        {
            _pick = null;
            WithdrawConfirm();
            Bars.Discard();
        }
    }

    private static string PickTitle(HudBar? bar, int slot) =>
        slot < 0 ? KilnText.T("hudbars.panel_title") : KilnText.T("hudbars.pick_title", ("bar", BarName(bar ?? HudBar.Health)), ("slot", SlotName((BarColorSlot)slot)));

    // One bar: place, hide, order, colours. Answers where the content ends. Tight: the inspector is short, and the body scrolls past it.
    private float BarBody(SystemDraw d, UiBody body, HudBar bar, BarsLayout layout, BarEditsSupport support, bool canEdit)
    {
        var ui = d.Ui;
        var k = d.Kit;
        float x0 = body.X0, x1 = body.X1, y = body.Top;
        var e = layout.Of(bar);
        var can = canEdit && support.Bars;
        y = Unavailable(d, x0, x1, y, support, showPanel: false);

        // the offset in whole UI units (the 1080 canvas the HUD parts use); Shift steps ten, Ctrl a hundred
        long dx = (long)MathF.Round(e.X), dy = (long)MathF.Round(e.Y);
        var label = d.U(120);
        k.Text(x0, y + d.U(8), KilnText.T("hudbars.right"), GameTextStyle.UiSecondary, 19, UiToken.Sub);
        if (k.Stepper("hudbars.dx." + bar, x0 + label, y, ref dx, -(long)BarsOps.MoveMax, (long)BarsOps.MoveMax,
                new UiStepperOptions { Step = 1, Compact = true, Disabled = !can, PlateWidth = 96, Tip = KilnText.T("hudbars.right_tip") }))
            ChangeBars(l => BarsOps.Move(l, bar, dx, l.Of(bar).Y));
        y += d.U(46);
        k.Text(x0, y + d.U(8), KilnText.T("hudbars.down"), GameTextStyle.UiSecondary, 19, UiToken.Sub);
        if (k.Stepper("hudbars.dy." + bar, x0 + label, y, ref dy, -(long)BarsOps.MoveMax, (long)BarsOps.MoveMax,
                new UiStepperOptions { Step = 1, Compact = true, Disabled = !can, PlateWidth = 96, Tip = KilnText.T("hudbars.down_tip") }))
            ChangeBars(l => BarsOps.Move(l, bar, l.Of(bar).X, dy));
        y += d.U(46);

        var hidden = e.Hidden == true;
        k.At(x0, y);
        using (ui.PushVar(UiStyleVar.ItemSpacing, d.U(12), d.U(4)))
        {
            if (ui.Toggle(KilnText.T("hudbars.hide") + "##kiln.hud.bars.hide", ref hidden, new UiWidgetOptions { Disabled = !can, Compact = true }))
                ChangeBars(l => BarsOps.SetHidden(l, bar, hidden));
        }
        y += d.U(44);

        // its place in the order, from the top: the words on the left, the two buttons on the right
        var place = layout.EffectiveOrder.PlaceOf(bar);
        var up = KilnText.T("hudbars.order_up");
        var down = KilnText.T("hudbars.order_down");
        var (uw, _) = k.ButtonSize(up, compact: true);
        var (dw, _) = k.ButtonSize(down, compact: true);
        var upX = x1 - dw - d.U(10) - uw;
        var orderText = KilnText.T("widgets.labelled", ("label", KilnText.T("hudbars.order")),
            ("value", KilnText.T("hudbars.order_value", ("place", (place + 1).ToString(System.Globalization.CultureInfo.CurrentCulture)))));
        k.Text(x0, y + d.U(8), d.Fit(orderText, GameTextStyle.UiSecondary, 19, Math.Max(0, upX - x0 - d.U(8))),
            GameTextStyle.UiSecondary, 19, UiToken.Sub);
        if (k.ButtonAt(upX, y, up + "##kiln.hud.bars.up", UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, Disabled = !can || place == 0 }))
            ChangeBars(l => BarsOps.MoveInOrder(l, bar, -1));
        if (k.ButtonAt(x1 - dw, y, down + "##kiln.hud.bars.down", UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, Disabled = !can || place == 2 }))
            ChangeBars(l => BarsOps.MoveInOrder(l, bar, 1));
        y += d.U(50);

        y = d.Divider(x0, x1, y, KilnText.T("hudbars.colors"));
        foreach (var slot in BarColors.Slots)
            y = ColorRow(d, x0, x1, y, SlotName(slot), e.Color(slot), "bar:" + BarWord(bar), (int)slot, can);
        return y + d.U(16);
    }

    // The panel and the status list.
    private float AllBody(SystemDraw d, UiBody body, BarsLayout layout, BarEditsSupport support, bool canEdit)
    {
        var ui = d.Ui;
        var k = d.Kit;
        float x0 = body.X0, x1 = body.X1, y = body.Top;
        y += d.Paragraph(x0, y, x1 - x0, KilnText.T("hudbars.whose.all"), GameTextStyle.UiBody, 22, UiToken.Sub, maxLines: 3, lineGap: 1.3f) + d.U(8);
        y = Unavailable(d, x0, x1, y, support, showPanel: true);
        y = d.Divider(x0, x1, y, KilnText.T("hudbars.panel"));
        y = ColorRow(d, x0, x1, y, KilnText.T("hudbars.panel_title"), layout.Panel, AllKey, -1, canEdit && support.Panel);
        y += d.U(12);
        var up = layout.StatusUp == true;
        k.At(x0, y);
        using (ui.PushVar(UiStyleVar.ItemSpacing, d.U(12), d.U(4)))
        {
            if (ui.Toggle(KilnText.T("hudbars.status_up") + "##kiln.hud.bars.statusup", ref up, new UiWidgetOptions { Disabled = !(canEdit && support.Bars), Compact = true }))
                ChangeBars(l => BarsOps.SetStatusUp(l, up));
        }
        y += d.U(48);
        y += d.Paragraph(x0, y, x1 - x0, KilnText.T("hudbars.status_note"), GameTextStyle.UiSecondary, 18, UiToken.Muted, maxLines: 3, lineGap: 1.2f) + d.U(12);
        return y;
    }

    // Why the bars (or the panel) cannot be changed here, in the table's or Kiln's words: one paragraph per distinct reason.
    private float Unavailable(SystemDraw d, float x0, float x1, float y, BarEditsSupport support, bool showPanel)
    {
        var shownBars = false;
        if (!support.Bars && support.BarsWhy.Length > 0)
        {
            shownBars = true;
            y += d.Paragraph(x0, y, x1 - x0, KilnText.T("hudbars.unavailable", ("why", support.BarsWhy)), GameTextStyle.UiSecondary, 18, UiToken.Warn, maxLines: 4, lineGap: 1.2f) + d.U(10);
        }
        if (showPanel && !support.Panel && support.PanelWhy.Length > 0 && (!shownBars || support.PanelWhy != support.BarsWhy))
            y += d.Paragraph(x0, y, x1 - x0, KilnText.T("hudbars.unavailable_panel", ("why", support.PanelWhy)), GameTextStyle.UiSecondary, 18, UiToken.Warn, maxLines: 4, lineGap: 1.2f) + d.U(10);
        return y;
    }

    // A colour's row: its name, and a chip with the colour (or "the game's own"); a click opens the picker.
    private float ColorRow(SystemDraw d, float x0, float x1, float y, string name, uint? color, string key, int slot, bool can)
    {
        var h = d.U(38);
        var (clicked, item) = d.Hit("##kiln.hud.bars.c" + key + slot, x0, y, x1, y + h, disabled: !can);
        if (item.Hovered && can) d.Rect(x0, y, x1, y + h, d.C(UiToken.Gold, 0.10f));
        d.Text(x0 + d.U(6), y + d.U(7), name, GameTextStyle.UiSecondary, 19, can ? UiToken.Sub : UiToken.Muted);
        var cw = d.U(150);
        float cx1 = x1 - d.U(6), cx0 = cx1 - cw, cy0 = y + d.U(5), cy1 = y + h - d.U(5);
        if (color is { } c)
        {
            d.Rect(cx0, cy0, cx1, cy1, BarColors.ToColor(c));
            d.Rect(cx0, cy0, cx1, cy1, d.C(UiToken.Edge, 0.9f), Math.Max(1, d.U(1)));
        }
        else
        {
            d.Rect(cx0, cy0, cx1, cy1, d.C(UiToken.Panel, 0.9f));
            d.Rect(cx0, cy0, cx1, cy1, d.C(UiToken.Edge, 0.8f), Math.Max(1, d.U(1)));
            var text = d.Fit(KilnText.T("hudbars.default"), GameTextStyle.UiSecondary, 17, cw - d.U(10));
            var (tw, th) = d.Measure(text, GameTextStyle.UiSecondary, 17);
            d.Text(cx0 + (cw - tw) / 2, cy0 + (cy1 - cy0 - th) / 2, text, GameTextStyle.UiSecondary, 17, UiToken.Muted);
        }
        if (item.Focused) d.Focus(x0, y, x1, y + h);
        if (clicked && can) _pick = (key, slot);
        return y + h;
    }

    // The picker for one colour: Game default and Done, then the saturation / value square with its hue bar and the swatches
    // (UiDraw.ColorPickerWithAlpha). A colour set keeps the alpha it had (none: the game's) unless its code names one.
    private float PickBody(SystemDraw d, UiBody body, HudBar? bar, int slot, BarsLayout layout, BarEditsSupport support, bool canEdit)
    {
        var ui = d.Ui;
        var k = d.Kit;
        float x0 = body.X0, x1 = body.X1, y = body.Top;
        var current = slot < 0 ? layout.Panel : layout.Of(bar ?? HudBar.Health).Color((BarColorSlot)slot);
        var supported = slot < 0 ? support.Panel : support.Bars;
        var can = canEdit && supported;
        if (!supported) y = Unavailable(d, x0, x1, y, support, showPanel: slot < 0);
        // the game's own: clears the field (Kiln does not read the game's colour, so the chip cannot show it)
        var def = KilnText.T("hudbars.game_default");
        var (dw, _) = k.ButtonSize(def, compact: true);
        if (k.ButtonAt(x0, y, def + "##kiln.hud.bars.gamedefault", UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, Disabled = !can || current is null }))
            SetPicked(bar, slot, null);
        if (k.ButtonAt(x0 + dw + d.U(12), y, KilnText.T("hudbars.done") + "##kiln.hud.bars.done", UiButtonKind.Primary, new UiWidgetOptions { Compact = true }))
            _pick = null;
        y += k.ButtonHeight(compact: true) + d.U(12);
        var seed = current is { } cur ? BarColors.Shown(cur) : SeedOf(bar, slot);
        var side = Math.Min(d.U(170), Math.Max(d.U(90), x1 - x0 - d.U(64)));
        k.At(x0, y);
        var id = "hudbars." + (bar is { } b ? BarWord(b) : "panel") + "." + slot;
        var picked = seed;
        if (ui.ColorPickerWithAlpha(id, ref picked, BarColors.Presets, side) && can)
            SetPicked(bar, slot, BarColors.Picked(picked, seed, current));
        return ui.Cursor.ScreenY + d.U(10);
    }

    // where an unset colour's picker starts: near what the game draws the bar in (the picker's own start, not a claim about the game)
    private static Color SeedOf(HudBar? bar, int slot) => slot < 0 ? new Color(50, 50, 56) : bar switch
    {
        HudBar.Health => new Color(200, 50, 50),
        HudBar.Mana => new Color(50, 100, 200),
        _ => new Color(110, 180, 60),
    };

    private void SetPicked(HudBar? bar, int slot, uint? rgba)
    {
        if (slot < 0) ChangeBars(l => BarsOps.SetPanel(l, rgba));
        else if (bar is { } b) ChangeBars(l => BarsOps.SetColor(l, b, (BarColorSlot)slot, rgba));
    }
}
