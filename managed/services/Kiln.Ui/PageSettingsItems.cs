// SPDX-License-Identifier: MIT
// The Settings form's item page: a setting that holds the game's items ([ItemPicker]; the rules are SettingItemLists.cs) shows
// the chosen ones' icons and a button in its row; the button opens this page in the form's panel, with the inspector still
// beside it. A search over every item (Ctrl+F, Y / Triangle), what the list shows (a list setting's chosen ones first, every
// item, a category), the rows (a press adds or removes a list's item; for one item it is the choice and the form comes back),
// and Done, Undo and Remove all (one item that may be none: No item). Each press applies at once, as every other setting of
// the form does. Esc / B is Done. Render thread.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface
using System.Globalization;

namespace Kiln;

internal sealed partial class PageSettings
{
    // the icons in a setting's row: at most this many, this many units, this far apart and from the button
    internal const int ItemIcons = 6;
    internal const float ItemIconSize = 32, ItemIconGap = 6;
    // the page's view drop-down beside its search box
    private const float ViewsWidth = 250;

    private readonly SettingItemRows _itemRows = new();
    private readonly UiScrollList _itemList = new();
    private string? _itemsOf;      // the field whose item page is open (null: the form)
    private int _itemRowsSeen;     // the rows the list's captions were given for
    private bool _itemsEntered;    // the page's first frame: it takes the focus
    private bool _itemsFocusDone;  // move focus to Done on the next frame (button disabled or view became empty)
    private ItemId? _itemsSelectWhenReady;  // single-item setting opened before the catalog finished loading
    private string? _itemsLeft;    // the field whose item page closed: its button takes the focus back

    /// <summary>The field whose item page is open, or null (tests).</summary>
    internal string? ItemsOf => _itemsOf;

    /// <summary>What the item page lists (tests).</summary>
    internal SettingItemRows ItemRows => _itemRows;

    internal void OpenItems(SettingField f, object? value)
    {
        if (f.Items is not { } spec || !f.Editable) return;
        _itemsOf = _inspected = f.Key;
        _itemsEntered = true;
        _itemsFocusDone = false;
        _itemsSelectWhenReady = null;
        _itemsLeft = null;
        _itemRowsSeen = -1;
        _itemRows.Open();
        _itemList.Selected = -1;
        // one item: the list starts at the one it holds, else at its top (asked for both, a list takes the top)
        if (!spec.Many && SettingItemLists.Parse(spec, value) is [var text] && SettingItemLists.IdOf(text) is { } id)
        {
            if (!GameItemCatalog.Ready)
            {
                _itemsSelectWhenReady = id;
                _itemList.ScrollToTop();
                return;
            }
            var rows = _itemRows.Rows(spec, value);
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Id != id) continue;
                _itemList.Selected = i;
                _itemList.Reveal();
                return;
            }
        }
        _itemList.ScrollToTop();
    }

    // back to the form, on the setting's row, where it was scrolled to
    private void CloseItems(string ownerId)
    {
        _itemsLeft = _itemsOf;
        _itemsOf = null;
        _itemsFocusDone = false;
        _itemsSelectWhenReady = null;
        if (SettingsDirectory.Term(_formTerm).Length == 0 && _ownerState.TryGetValue(ownerId, out var saved) && saved.HasScroll)
            _pendingScroll = new PendingScroll(ownerId, saved.ScrollUnits, saved.Grow, ScrollRestoreFrames, false);
    }

    private void ForgetItems()
    {
        _itemsOf = _itemsLeft = null;
        _itemsEntered = _itemsFocusDone = false;
        _itemsSelectWhenReady = null;
    }

    // the open page's setting; null (and the page closed) when it is gone or cannot be changed here any more
    private SettingField? ItemsField(SettingsOwner owner)
    {
        if (_itemsOf is null) return null;
        if (owner.Fields.FirstOrDefault(x => x.Key == _itemsOf) is { Items: not null, Editable: true } f && Dressed(owner, f, out _).Editable) return f;
        CloseItems(owner.Id);
        return null;
    }

    private void ItemsPanel(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, SettingField f, SettingItemSpec spec, UiCursor p)
    {
        var s = ctx.Scale;
        float px = p.WindowX, py = p.WindowY, pr = px + p.WindowWidth, pb = py + p.WindowHeight;
        var close = false;
        Header(ui, ctx, t, f.Label, p, owner.Name, () => close = true);
        var value = _editor.Shown(owner.Id, f);
        var g = Grow(t);
        var top = py + (FormSearchTop + (g - 1) * TitleGrow) * s;

        // the search, and beside it what the list shows
        var views = _itemRows.Views(spec, value);
        float x0 = px + 31 * s, x1 = pr - 31 * s;
        var viewsX = x1 - Math.Min(ViewsWidth * g * s, (x1 - x0) * 0.45f);
        ui.PlaceNextWidget(x0, top, viewsX - 12 * s, top + 47 * s);
        var search = _itemRows.Search;
        if (ui.SearchField("##kiln.settings.items.search", ref search, KilnText.T("widgets.items.search")))
        {
            _itemsSelectWhenReady = null;
            _itemRows.SetSearch(spec, search);
            _itemList.ScrollToTop();
        }
        var box = ui.LastWidget;
        if (box.Active) ctx.HoldKeys();
        if (box.Focused) ctx.Focused(FieldKey(f.Key));  // as the form's search: the menu opened again on it would start typing
        ui.PlaceNextWidget(viewsX, top, x1, top + 47 * s);
        var view = _itemRows.View;
        if (ui.Dropdown("##kiln.settings.items.view", ref view, views) && view != _itemRows.View)
        {
            _itemsSelectWhenReady = null;
            _itemRows.View = view;
            _itemList.ScrollToTop();
        }
        if (ui.LastWidget.Active) ctx.HoldKeys();

        // the buttons under the list, on as many rows as they need
        string?[] labels =
        [
            KilnText.T("settingspage.items.done"), KilnText.T("settingspage.undo"),
            spec.Many ? KilnText.T("settingspage.items.remove_all") : spec.CanClear ? KilnText.T("settingspage.items.none") : null,
        ];
        var widths = new float[labels[2] is null ? 2 : 3];
        for (var i = 0; i < widths.Length; i++) widths[i] = BarButtonWidth(ui.MeasureStyledText(labels[i]!, GameTextStyle.UiButton).Width, s);
        var (slots, lines) = BarRows(widths, px + 30 * s, pr - 30 * s, s);
        var barY = pb - (BarHeight + (lines - 1) * BarRow) * s;

        var rows = _itemRows.Rows(spec, value);
        var wasFocused = _itemList.Focused;
        if (_itemRowsSeen != _itemRows.Revision)
        {
            _itemRowsSeen = _itemRows.Revision;
            _itemList.SetCaptions(_itemRows.Captions);
            if (_itemList.Selected >= rows.Count) _itemList.Selected = rows.Count - 1;
            if (wasFocused && !_itemsEntered)
            {
                if (rows.Count == 0) _itemsFocusDone = true;
                else _itemList.Reveal();
            }
        }
        if (_itemsSelectWhenReady is { } pendingId && GameItemCatalog.Ready)
        {
            _itemsSelectWhenReady = null;
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Id != pendingId) continue;
                _itemList.Selected = i;
                _itemList.Reveal();
                break;
            }
        }
        var listY = top + (47 + 14) * s;
        if (rows.Count == 0)
        {
            var words = !GameItemCatalog.Ready ? "widgets.items.loading" : _itemRows.ShowsChosen(spec) ? "settingspage.items.empty" : "widgets.items.none";
            SettingsDraw.Paragraph(ui, t, KilnText.T(words), GameTextStyle.UiBody, UiToken.Sub, x0 + 8 * s, listY + 20 * s, x1 - x0 - 16 * s, s);
        }
        SettingItemRow? pressed = null;
        string? given = null;  // the value this frame gave the setting
        // a row that says which of several items of one name it is has a second line: the taller row while the list has any
        var rowUnits = _itemRows.HasNotes ? Math.Max(ModRow * g, t.Metric(UiMetric.LibraryRow)) : ModRow * g;
        SettingsDraw.MoveTo(ui, x0, listY);
        if (ui.BeginChild("kiln.settings.items", x1 - x0, Math.Max(ModRow * s, barY - 10 * s - listY), UiChildFlags.NavFlattened,
                UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse))
        {
            try
            {
                if (rows.Count > 0 && _itemList.Begin(ui, "kiln.settings.items", rows.Count, rowUnits))
                {
                    var focus = _itemsEntered ? Math.Max(_itemList.Selected, _itemRows.Captions.Count > 0 ? 1 : 0) : -1;
                    using (ui.TokenOverride(OwnerIcons))
                        foreach (var i in _itemList.Visible)
                            if (i >= 0 && i < rows.Count && ItemRow(ui, spec, rows[i], i, i == focus, x1 - x0, s)) pressed = rows[i];
                    _itemList.End();
                }
            }
            finally
            {
                ui.EndChild();
            }
        }
        else ui.EndChild();

        ui.DrawRect(UiLayer.Window, px + 30 * s, barY, pr - 30 * s, barY + 1 * s, t[UiToken.Rule]);
        At(0);
        // with nothing listed (or after a pressed button became disabled), focus moves to Done once: never trapped across frames
        if ((_itemsEntered && rows.Count == 0) || _itemsFocusDone)
        {
            ui.FocusKeyboardHere();
            _itemsFocusDone = false;
        }
        if (ui.ActionButton(labels[0]!, UiButtonKind.Secondary, new UiWidgetOptions { Compact = true })) close = true;
        At(1);
        var canUndo = _editor.History.CanUndoKey(owner.Id, f.Key);
        if (ui.ActionButton(labels[1]!, UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, Disabled = !canUndo }))
        {
            _editor.Undo(_target, owner.Id, ctx.NowMs);
            _owners = null;
            if (!_editor.History.CanUndoKey(owner.Id, f.Key)) _itemsFocusDone = true;
        }
        if (widths.Length > 2)
        {
            At(2);
            var none = SettingItemLists.Parse(spec, value).Count == 0;
            if (ui.ActionButton(labels[2]!, UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, Disabled = none }))
            {
                Give(SettingItemLists.Format(spec, []));
                if (spec.Many) _itemsFocusDone = true;
                close |= !spec.Many;
            }
        }
        _itemsEntered = false;

        if (pressed is { } row)
        {
            if (!spec.Many)
            {
                if (row.Id is { } id) Give(SettingItemLists.With(spec, value, id));
                close = true;
            }
            else if (row.Text is { } text) Give(SettingItemLists.Without(spec, value, text));
            else if (row.Id is { } add) Give(SettingItemLists.With(spec, value, add));
        }
        if (close) CloseItems(owner.Id);
        else if (given is not null && _itemRows.ShowsChosen(spec))
        {
            // what was removed is gone from the list, and the focus with it: the row now in its place takes it, or Done
            if (_itemRows.Rows(spec, given).Count == 0) _itemsFocusDone = true;
            else _itemList.Reveal();
        }

        void At(int i) => SettingsDraw.MoveTo(ui, slots[i].X, barY + (BarButtonTop + slots[i].Row * BarRow) * s);
        void Give(string v) => _editor.Change(_target, owner.Id, f, given = v, false, ctx.NowMs, merge: false);
    }

    // a caption, or an item: its icon, its name, whether it is chosen and what a press does; true when it was pressed
    private bool ItemRow(UiDraw ui, SettingItemSpec spec, SettingItemRow r, int i, bool focus, float rowW, float s)
    {
        if (r.Caption is { } caption)
        {
            ui.ListCaption(caption, r.Count.ToString(CultureInfo.CurrentCulture));
            return false;
        }
        if (focus) ui.FocusKeyboardHere();
        var trailing = spec.Many ? KilnText.T(r.Chosen ? "settingspage.items.remove" : "settingspage.items.add") : null;
        var badge = r.Id is null ? KilnText.T("settingspage.items.unknown") : r.Chosen ? KilnText.T("settingspage.items.chosen") : null;
        // at large menu and text sizes, both columns together leave only a few letters for the item's name: drop the
        // redundant one so the name stays readable (in Chosen every row is already chosen; elsewhere keep the badge)
        if (trailing is not null && badge is not null)
        {
            var badgeCol = Math.Max(ui.MeasureStyledText(badge, GameTextStyle.UiMark).Width + 36 * s, 147 * s) + 12 * s;
            var trailCol = Math.Max(ui.MeasureStyledText(trailing, GameTextStyle.UiSecondary).Width, 54 * s) + 12 * s;
            if (rowW - 105 * s - badgeCol - trailCol < 180 * s)
            {
                if (r.Id is not null && _itemRows.ShowsChosen(spec)) badge = null;
                else trailing = null;
            }
        }
        var row = new UiRowContent
        {
            Title = r.Name,
            Subtitle = r.Note,
            Icon = r.Id is { } id ? SettingItems.Picture(id) : null,
            Trailing = trailing,
            Badge = badge,
            Tone = r.Id is null ? UiTone.Warn : UiTone.Ok,
        };
        var key = r.Key ?? SettingItemLists.RowKey(r.Id, r.Text);
        if (!ui.ListRow(key, row, new UiWidgetOptions { Selected = i == _itemList.Selected })) return false;
        _itemList.Selected = i;
        return true;
    }

    // an item setting's picker in its row: the chosen items' icons (as many as fit) and the button that opens the page
    private void ItemsButton(UiDraw ui, UiTokens t, SettingField f, object? shown, float x0, float y0, float x1, float y1, float s)
    {
        var spec = f.Items!;
        var button = ItemsButtonWidth(ui, f, shown, x1 - x0, s);
        var icons = ItemsIcons(f, shown, x1 - x0 - button, s);
        var texts = SettingItemLists.Parse(spec, shown);
        for (var i = 0; i < icons; i++)
        {
            var x = x0 + i * (ItemIconSize + ItemIconGap) * s;
            SettingsDraw.ItemTile(ui, t, x, MathF.Round((y0 + y1 - ItemIconSize * s) / 2), ItemIconSize, SettingItemLists.IdOf(texts[i]), t[UiToken.FieldEdge], s);
        }
        ui.PlaceNextWidget(x1 - button, y0, x1, y1);
        var words = SettingsDraw.Fit(ui, SettingItemLists.ButtonWords(spec, shown), GameTextStyle.UiButton, button - 2 * BarButtonPad * s);
        if (words.Contains("##", StringComparison.Ordinal)) words = words.Replace("##", "# #", StringComparison.Ordinal);
        if (ui.ActionButton(words + "###" + f.Key, UiButtonKind.Secondary, new UiWidgetOptions { Compact = true })) OpenItems(f, shown);
    }

    /// <summary>An item setting's button's width in pixels, for its words, at most <paramref name="max"/>.</summary>
    internal static float ItemsButtonWidth(UiDraw ui, SettingField f, object? shown, float max, float s) =>
        Math.Min(max, BarButtonWidth(ui.MeasureStyledText(SettingItemLists.ButtonWords(f.Items!, shown), GameTextStyle.UiButton).Width, s));

    /// <summary>How many of the chosen items' icons <paramref name="room"/> pixels beside the button hold (<see cref="ItemIcons"/>
    /// at most).</summary>
    internal static int ItemsIcons(SettingField f, object? shown, float room, float s) =>
        Math.Clamp((int)MathF.Floor((room + 0.5f) / ((ItemIconSize + ItemIconGap) * s)), 0, Math.Min(ItemIcons, SettingItemLists.Parse(f.Items!, shown).Count));
}
