// SPDX-License-Identifier: MIT
// The HUD page's layouts (PageHud.cs is the page): the group "Layouts" at the top of the list, with "Your layout now" and a row
// for each saved layout. The inspector of the first saves what is on the screen under a name and takes one from a pasted code
// (shown first, saved with a click of its own); the inspector of a layout uses, copies, renames, saves over and removes it. Undo
// is there after a layout was used. What a layout is and does: UiLayouts.cs. Render thread.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

using System.Globalization;

namespace Kiln;

internal sealed partial class PageHud
{
    /// <summary>The clipboard (tests and the UI preview give their own). Read only when the player clicks Paste.</summary>
    internal static Func<string?> PasteText = static () => ClipboardText.Get(UiLayoutCode.MaxText);
    internal static Func<string, bool> CopyText = ClipboardText.Set;

    internal const string LayoutCaptionKey = "lay:caption";
    internal const string LayoutNowKey = "lay:now";
    private const string LayoutPrefix = "lay:n:";
    /// <summary>What Discord takes in one message.</summary>
    internal const int ChatMessage = 2000;

    private UiLayoutData? _pasted;           // the layout of a pasted code, shown and not saved
    private string _layoutName = "";         // the name field
    private string? _layoutNameOf;           // the row the field was filled for

    internal static string LayoutKey(string name) => LayoutPrefix + name;

    /// <summary>The row key is one of the layouts' (not the caption).</summary>
    internal static bool IsLayoutKey(string? key) => key == LayoutNowKey || LayoutNameOf(key) is not null;

    private static string? LayoutNameOf(string? key) =>
        key is not null && key.StartsWith(LayoutPrefix, StringComparison.Ordinal) ? key[LayoutPrefix.Length..] : null;

    private static bool LayoutRowExists(string key) => key == LayoutNowKey || UiLayoutStore.Find(LayoutNameOf(key)) is not null;

    /// <summary>The UI preview and tests: the page with a layouts row chosen and, with <paramref name="paste"/>, that text pasted.</summary>
    internal void StartLayouts(string? row, string? paste = null)
    {
        StartForPreview(row ?? LayoutNowKey, null);
        ForgetLayoutEdit();
        if (paste is not null) PasteLayout(paste);
    }

    /// <summary>What the page shows of the layouts now (tests): the row chosen, the pasted layout's name, the words of the last click.</summary>
    internal (string? Row, string? Pasted, string Said) LayoutsNow => (_chosen, _pasted?.Name, _status);

    private void ForgetLayoutEdit()
    {
        _pasted = null;
        _layoutNameOf = null;
    }

    private static UiRowContent LayoutRowOf(string key, string? used) => LayoutNameOf(key) is not { } name
        ? new UiRowContent { Title = KilnText.T("hudlayouts.now"), SmallIcon = true }
        : new UiRowContent
        {
            Title = name, SmallIcon = true, Tone = UiTone.Info,
            Badge = used is not null && UiLayoutData.SameName(used, name) ? KilnText.T("hudlayouts.used") : null,
        };

    // ---- what the buttons do ----

    private void SaidLayout(string text, bool good = true)
    {
        Note(text, good ? UiTone.Info : UiTone.Warn);
        if (good) UiGameLook.PlaySound(UiSound.Toggle);
    }

    private void SaidLayout(UiLayoutResult r, string done, string name)
    {
        if (r == UiLayoutResult.Done) SaidLayout(done);
        else SaidLayout(r switch
        {
            UiLayoutResult.NotFound => KilnText.T("hudlayouts.said.gone"),
            UiLayoutResult.EditorOpen => KilnText.T("hudlayouts.said.editor"),
            UiLayoutResult.NameTaken => KilnText.T("hudlayouts.said.taken", ("name", name)),
            UiLayoutResult.BadName => KilnText.T("hudlayouts.said.no_name"),
            _ => KilnText.T("hudlayouts.said.failed"),
        }, good: false);
    }

    internal void SaveLayout(string name)
    {
        if (UiLayoutData.CleanName(name) is not { } clean)
        {
            SaidLayout(UiLayoutResult.BadName, "", "");
            return;
        }
        if (UiLayoutStore.Find(clean) is { } there) AskSaveOver(there.Name);
        else SavedAs(UiLayouts.Save(clean));
    }

    private void SavedAs(UiLayoutData? layout)
    {
        if (layout is null) return;
        _chosen = LayoutKey(layout.Name);
        ForgetLayoutEdit();
        SaidLayout(KilnText.T("hudlayouts.said.saved", ("name", layout.Name)));
    }

    internal ConfirmRequest? AskSaveOver(string name) => AskLayout(
        new ConfirmQuestion(KilnText.T("hudlayouts.ask.over_title", ("name", name)), KilnText.T("hudlayouts.ask.over_text"),
            KilnText.T("hudlayouts.cancel"), KilnText.T("hudlayouts.save_over"), ConfirmTone.Destructive),
        () => SavedAs(UiLayouts.Save(name)));

    internal ConfirmRequest? AskRemoveLayout(string name) => AskLayout(
        new ConfirmQuestion(KilnText.T("hudlayouts.ask.remove_title", ("name", name)), KilnText.T("hudlayouts.ask.remove_text"),
            KilnText.T("hudlayouts.cancel"), KilnText.T("hudlayouts.remove"), ConfirmTone.Destructive),
        () =>
        {
            if (!UiLayoutStore.Remove(name)) return;
            _chosen = LayoutNowKey;
            ForgetLayoutEdit();
            SaidLayout(KilnText.T("hudlayouts.said.removed", ("name", name)));
        });

    private ConfirmRequest? AskLayout(ConfirmQuestion question, Action yes)
    {
        WithdrawConfirm();
        var asked = ConfirmPanel.Ask(question, act =>
        {
            Volatile.Write(ref _confirm, null);
            if (act) yes();
        });
        if (asked is not null) Volatile.Write(ref _confirm, asked);
        else SaidLayout(KilnText.T("hudlayouts.said.failed"), good: false);  // no surface to ask in
        return asked;
    }

    internal void CopyLayout(UiLayoutData layout)
    {
        if (UiLayoutCode.Write(layout) is not { } code) SaidLayout(KilnText.T("hudlayouts.said.too_big"), good: false);
        else if (!CopyText(code)) SaidLayout(KilnText.T("hudlayouts.said.copy_failed"), good: false);
        else SaidLayout(code.Length > ChatMessage
            ? KilnText.T("hudlayouts.said.copied_long", ("count", code.Length.ToString("N0", CultureInfo.CurrentCulture)))
            : KilnText.T("hudlayouts.said.copied"));
    }

    private void PasteLayout(string? text)
    {
        _pasted = UiLayoutCode.Read(text, out var problem);
        if (_pasted is null)
        {
            SaidLayout(UiLayouts.Words(problem), good: false);
            return;
        }
        _status = "";
        _chosen = LayoutNowKey;
        UiGameLook.PlaySound(UiSound.Toggle);
    }

    // ---- the inspector ----

    private void DrawLayoutInfo(SystemDraw d, PageRect r, string key, HudAvailability avail)
    {
        var ui = d.Ui;
        d.At(r.X, r.Y);
        if (!ui.BeginGamePanel("##kiln.hud.info", UiPanelStyle.Framed, r.Width / d.S, r.Height / d.S)) return;
        try
        {
            if (key != LayoutNowKey) _pasted = null;  // another row was chosen: the pasted one is dropped
            if (_pasted is { } pasted) PastedBody(d, r, pasted);
            else if (UiLayoutStore.Find(LayoutNameOf(key)) is { } layout) LayoutBody(d, r, layout, avail);
            else NowBody(d, r, avail);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    // One button of an inspector's foot.
    private readonly record struct FootButton(string Id, string Label, Action Do, bool Off = false, bool Main = false);

    // The foot, from the bottom up: the rows of buttons (a row that is too wide goes on in another one under it), over them the
    // words about the last click. `main` counts more than `over`, and the first of a row more than the next: where a large UI on a
    // small screen would leave no room for what is above, the last ones go into `rest`, for the end of the text (Rest).
    // Answers where the room above, from `top` on, ends.
    private float LayoutFoot(SystemDraw d, PageRect r, float top, FootButton[] over, FootButton[] main, out FootButton[] rest)
    {
        var k = d.Kit;
        float x0 = r.X + d.U(InfoX), x1 = r.Right - d.U(InfoX), y = d.FootBottom(r);
        FootButton[] all = [.. main, .. over];
        var fit = all.Length;
        for (; fit > 1; fit--)
        {
            var height = FootRow(d, x0, x1, y, main[..Math.Min(fit, main.Length)], false, false, out _)
                + (fit > main.Length ? FootRow(d, x0, x1, y, over[..(fit - main.Length)], true, false, out _) : 0);
            if (y - height - top >= d.U(135)) break;
        }
        rest = all[fit..];
        y -= FootRow(d, x0, x1, y, main[..Math.Min(fit, main.Length)], false, true, out var click);
        if (fit > main.Length)
        {
            y -= FootRow(d, x0, x1, y, over[..(fit - main.Length)], true, true, out var other);
            click ??= other;
        }
        if (_status.Length > 0 && Environment.TickCount64 - _statusAt > StatusMs) _status = "";
        if (_status.Length > 0)
        {
            var tone = _statusTone == UiTone.Warn ? UiToken.Warn : UiToken.Info;
            y -= k.ParagraphHeight(_status, GameTextStyle.UiSecondary, 18, x1 - x0, 4, 1.25f);
            d.Paragraph(x0, y, x1 - x0, _status, GameTextStyle.UiSecondary, 18, tone, lineGap: 1.25f, maxLines: 4);
            y -= d.U(8);
        }
        click?.Invoke();  // after everything is drawn: a click may change the page
        return y;
    }

    // One row of the foot, its lowest edge at `bottom`; answers its height with the gap over it. Without `draw` it only measures.
    private static float FootRow(SystemDraw d, float x0, float x1, float bottom, FootButton[] row, bool compact, bool draw, out Action? click)
    {
        var k = d.Kit;
        var h = k.ButtonHeight(compact);
        click = null;
        var places = new (int Line, float X)[row.Length];
        var (line, x) = (0, x0);
        for (var i = 0; i < row.Length; i++)
        {
            var (w, _) = k.ButtonSize(row[i].Label, compact);
            if (x > x0 && x + w > x1) (line, x) = (line + 1, x0);
            places[i] = (line, x);
            x += w + d.U(compact ? 10 : 14);
        }
        var height = (line + 1) * h + line * d.U(10);
        for (var i = 0; draw && i < row.Length; i++)
        {
            var b = row[i];
            if (k.ButtonAt(places[i].X, bottom - height + places[i].Line * (h + d.U(10)), b.Label + "##kiln.hud.lay." + b.Id,
                    b.Main ? UiButtonKind.Primary : UiButtonKind.Secondary, new UiWidgetOptions { Compact = compact, Disabled = b.Off }))
                click = b.Do;
        }
        return height + d.U(12);
    }

    // The buttons the foot had no room for, at the end of the text that scrolls.
    private static float Rest(SystemDraw d, UiBody body, float y, FootButton[] rest, out Action? click)
    {
        click = null;
        if (rest.Length == 0) return y;
        var height = FootRow(d, body.X0, body.X1, y, rest, true, false, out _);
        FootRow(d, body.X0, body.X1, y + height, rest, true, true, out click);
        return y + height + d.U(8);
    }

    private FootButton UndoButton(HudAvailability avail) => new("undo", KilnText.T("hudlayouts.undo"),
        () => SaidLayout(UiLayouts.Undo(), KilnText.T("hudlayouts.said.undone"), ""), Off: !avail.CanEdit || !UiLayouts.CanUndo);

    // "Your layout now": save it, or paste one.
    private void NowBody(SystemDraw d, PageRect r, HudAvailability avail)
    {
        float x0 = r.X + d.U(InfoX), x1 = r.Right - d.U(InfoX);
        if (_layoutNameOf != LayoutNowKey) (_layoutNameOf, _layoutName) = (LayoutNowKey, UiLayouts.FreeName());
        var none = UiLayoutStore.All().Count == 0;
        var y = d.InfoTop(r, "icons.statusIcons.location", KilnText.T("hudlayouts.group"), KilnText.T("hudlayouts.now"));
        var bottom = LayoutFoot(d, r, y,
            [new("paste", KilnText.T("hudlayouts.paste"), () => PasteLayout(PasteText())), UndoButton(avail)],
            [new("save", KilnText.T("hudlayouts.save"), () => SaveLayout(_layoutName), Main: true)], out var rest);
        var body = d.Kit.BeginBody("kiln.hud.lay.now", x0, x1, y, bottom);
        y = body.Top;
        y += d.Paragraph(body.X0, y, body.X1 - body.X0, KilnText.T(none ? "hudlayouts.none" : "hudlayouts.now_text"),
            GameTextStyle.UiBody, 23, UiToken.Sub, lineGap: 1.3f) + d.U(16);
        y = NameField(d, body, y);
        if (UiLayoutStore.IsReadOnly)
            y += d.Paragraph(body.X0, y, body.X1 - body.X0, KilnText.T("hudlayouts.read_only"), GameTextStyle.UiSecondary, 18, UiToken.Warn) + d.U(8);
        y = Rest(d, body, y, rest, out var click);
        d.Kit.EndBody(y);
        click?.Invoke();
    }

    // the name field; with `rename`, the name the layout has now, the button that gives it the new one is beside it
    private float NameField(SystemDraw d, UiBody body, float y, string? rename = null)
    {
        var width = body.X1 - body.X0;
        var label = KilnText.T("hudlayouts.rename");
        var (button, _) = d.Kit.ButtonSize(label, compact: true);
        if (rename is not null) width = Math.Max(width / 2, width - button - d.U(12));
        d.Text(body.X0, y, KilnText.T("hudlayouts.name"), GameTextStyle.UiSecondary, 19, UiToken.Sub);
        y += d.Line(GameTextStyle.UiSecondary, 19) + d.U(6);
        d.At(body.X0, y);
        d.Ui.TextBox("##kiln.hud.lay.name", ref _layoutName, "", UiLayoutData.MaxName * 4, new UiWidgetOptions { Width = width / d.S });
        if (rename is not null && d.Kit.ButtonAt(body.X0 + width + d.U(12), y + d.U(5), label + "##kiln.hud.lay.rename", UiButtonKind.Secondary,
                new UiWidgetOptions { Compact = true, Disabled = _layoutName == rename }))
            RenameLayout(rename);
        return y + d.Kit.ButtonHeight() + d.U(12);
    }

    // What a layout holds, in rows.
    private static float Holds(SystemDraw d, UiBody body, float y, UiLayoutInfo info)
    {
        static string Count(int n) => n.ToString("N0", CultureInfo.CurrentCulture);
        y = d.Pair(body.X0, body.X1, y, KilnText.T("hudlayouts.windows"), Count(info.Windows));
        y = d.Pair(body.X0, body.X1, y, KilnText.T("hudlayouts.pieces"), Count(info.HudPieces));
        if (info.Hidden.Count == 0) y = d.Pair(body.X0, body.X1, y, KilnText.T("hudlayouts.hides"), KilnText.T("hudlayouts.nothing"));
        else
            y += d.U(8) + d.Paragraph(body.X0, y + d.U(8), body.X1 - body.X0, KilnText.T("hudlayouts.hides_list", ("list", Few(info.Hidden, 8))),
                GameTextStyle.UiSecondary, 19, UiToken.Warn, lineGap: 1.2f) + d.U(8);
        if (info.MissingPlaces > 0)
            y += d.U(8) + d.Paragraph(body.X0, y + d.U(8), body.X1 - body.X0,
                KilnText.Plural("hudlayouts.missing", info.MissingPlaces, ("mods", Few([.. info.MissingMods.Select(SettingsOwners.ModName)], 5))),
                GameTextStyle.UiSecondary, 19, UiToken.Info, lineGap: 1.2f) + d.U(8);
        return y;
    }

    // The first of a list: a pasted code may hold thousands.
    private static string Few(IReadOnlyList<string> all, int most) => all.Count <= most ? string.Join(", ", all)
        : KilnText.Plural("hudlayouts.more", all.Count - most, ("list", string.Join(", ", all.Take(most))));

    private void LayoutBody(SystemDraw d, PageRect r, UiLayoutData layout, HudAvailability avail)
    {
        float x0 = r.X + d.U(InfoX), x1 = r.Right - d.U(InfoX);
        var name = layout.Name;
        var key = LayoutKey(name);
        if (_layoutNameOf != key) (_layoutNameOf, _layoutName) = (key, name);
        var y = d.InfoTop(r, "icons.statusIcons.location", KilnText.T("hudlayouts.caption"), name);
        var bottom = LayoutFoot(d, r, y,
            [
                new("copy", KilnText.T("hudlayouts.copy"), () => CopyLayout(layout)),
                new("over", KilnText.T("hudlayouts.save_over"), () => AskSaveOver(name)),
                new("remove", KilnText.T("hudlayouts.remove"), () => AskRemoveLayout(name)),
            ],
            [
                new("use", KilnText.T("hudlayouts.use"), () => SaidLayout(UiLayouts.Use(name), KilnText.T("hudlayouts.said.used", ("name", name)), name), Off: !avail.CanEdit, Main: true),
                UndoButton(avail),
            ], out var rest);
        var body = d.Kit.BeginBody("kiln.hud.lay.one", x0, x1, y, bottom);
        y = Holds(d, body, body.Top, UiLayouts.Info(layout)) + d.U(14);
        y = NameField(d, body, y, name);
        y = Rest(d, body, y, rest, out var click);
        d.Kit.EndBody(y);
        click?.Invoke();
    }

    internal void RenameLayout(string name)
    {
        var r = UiLayouts.Rename(name, _layoutName);
        var now = UiLayoutData.CleanName(_layoutName) ?? name;
        if (r == UiLayoutResult.Done)
        {
            _chosen = LayoutKey(now);
            ForgetLayoutEdit();
        }
        SaidLayout(r, KilnText.T("hudlayouts.said.renamed", ("name", now)), now);
    }

    // A pasted layout: what it holds, before anything is saved or changed.
    private void PastedBody(SystemDraw d, PageRect r, UiLayoutData layout)
    {
        float x0 = r.X + d.U(InfoX), x1 = r.Right - d.U(InfoX);
        var y = d.InfoTop(r, "icons.statusIcons.location", KilnText.T("hudlayouts.from_code"), layout.Name);
        var bottom = LayoutFoot(d, r, y, [],
            [
                new("keep", KilnText.T("hudlayouts.keep"), () => SavedAs(UiLayoutStore.Add(layout)), Main: true),
                new("cancel", KilnText.T("hudlayouts.cancel"), ForgetLayoutEdit),
            ], out var rest);
        var body = d.Kit.BeginBody("kiln.hud.lay.pasted", x0, x1, y, bottom);
        y = body.Top + d.Paragraph(body.X0, body.Top, body.X1 - body.X0, KilnText.T("hudlayouts.preview"), GameTextStyle.UiBody, 22, UiToken.Sub, lineGap: 1.3f) + d.U(12);
        y = Rest(d, body, Holds(d, body, y, UiLayouts.Info(layout)), rest, out var click);
        d.Kit.EndBody(y);
        click?.Invoke();
    }
}
