// SPDX-License-Identifier: MIT
// Issue #44 phase 1c: private Ctrl+R history search panel over the *unchanged*
// original game chat editor. Key handling and acceptance stay on the UI thread.
namespace Kiln;

// Guard the managed renderer from a malformed or stale native snapshot.
// This is pure and exercised without Enshrouded in Kiln.Ui.Tests.
internal static class ChatSearchDisplayRules
{
    internal static bool Valid(in UiNative.ChatSearch s) =>
        s.Active != 0 && s.Count <= 10 && s.QueryLen <= 256 &&
        float.IsFinite(s.X) && float.IsFinite(s.Y) &&
        float.IsFinite(s.Width) && float.IsFinite(s.Height) &&
        s.Width > 0 && s.Height > 0 && s.First <= s.Total &&
        s.Count <= s.Total - s.First &&
        (s.Total == 0 || (s.Selected < s.Total && s.Selected >= s.First &&
                          s.Selected < s.First + s.Count));
}

internal static unsafe class ChatSearchPanel
{
    private static (uint Field, uint Generation, uint First, uint Selected, float Row, float Child)? _drawnSelection;

    internal static void Draw(UiDraw ui)
    {
        var snapshot = UiNative.ChatSearchInput();
        if (snapshot is not { } input || !ChatSearchDisplayRules.Valid(input))
        {
            _drawnSelection = null;
            return;
        }

        var count = (int)input.Count;
        var rows = Math.Max(1, count);
        // The non-focusable list does not steal Enter/Tab/Escape from the
        // native chat key router. Same flags and player theme as completion.
        const uint flags = ImGuiFlags.NoTitleBar | ImGuiFlags.NoResize | ImGuiFlags.NoMove | ImGuiFlags.NoScrollbar |
                           ImGuiFlags.NoSavedSettings | ImGuiFlags.NoFocusOnAppearing | ImGuiFlags.NoNav;
        var hovered = false;
        ui.PushStyleRaw(UiStyle.Player);  // first: the sizes below are at the look's scale, as its text (Ui.Scale is the look's)
        try
        {
            var s = ui.Scale;
            var hint = KilnText.T("chat.search.hint");
            var query = KilnText.T("widgets.labelled", ("label", KilnText.T("chat.search.query")), ("value", UiNative.ChatSearchQuery(input)));
            var (hintHeight, rowText) = ChatPopupMetrics.Measure(ui, hint);
            var rowHeight = ChatCompletionDisplayRules.RowHeight(s, rowText);
            var rowsHeight = ChatCompletionDisplayRules.RowsHeight(s, rowHeight, rows);
            // two header lines: the hint and the query
            var height = ChatCompletionDisplayRules.PopupHeight(
                s, ChatCompletionDisplayRules.HeaderHeight(s, hintHeight, 2), rowsHeight);
            var (x, y, width, popupHeight) = ChatCompletionDisplayRules.PopupRect(
                ui, input.X, input.Y, input.Width, input.Height, height);
            rowsHeight = Math.Max(4f, rowsHeight - (height - popupHeight));
            // The popup's own padding and spacing, as the completion list's (the look's padding clipped the rows).
            using var pad = ui.PushVar(UiStyleVar.WindowPadding, ChatCompletionDisplayRules.PadX * s, ChatCompletionDisplayRules.PadY * s);
            using var gap = ui.PushVar(UiStyleVar.ItemSpacing, 8f * s, ChatCompletionDisplayRules.Gap * s);
            ui.NextWindowPos(x, y, 1);
            ui.NextWindowSize(width, popupHeight, 1);
            var visible = ui.BeginWindowNoClose(KilnText.T("chat.search.title") + "###kiln.chat.search", flags);
            try
            {
                if (!visible) return;
                using (ui.FontSize(ChatPopupMetrics.HintFont))
                {
                    ui.Text(hint);
                    ui.Text(query);
                }
                var rowsVisible = ChatPopupMetrics.BeginRows(ui, "##kiln.chat.search.rows", rowsHeight);
                try
                {
                    if (!rowsVisible) return;
                    var selection = (input.Field, input.Index, input.First, input.Selected, rowHeight, rowsHeight);
                    using (ui.FontSize(ChatPopupMetrics.RowFont))
                    {
                        if (count == 0)
                            ui.Text(KilnText.T("chat.search.none"));
                        else for (var i = 0; i < count; ++i)
                        {
                            var absolute = input.First + (uint)i;
                            var line = UiNative.ChatSearchLine(input, i);
                            if (ui.Selectable(line + "##chat-history-" + absolute,
                                              absolute == input.Selected, 0, rowHeight))
                                UiNative.ChatSearchSelect(input, absolute);
                            // Usually all ten fit, but a small screen/large look can make even this page scroll.
                            if (_drawnSelection != selection && absolute == input.Selected) ui.ScrollHere();
                            if (ui.ItemHovered) hovered = true;
                        }
                    }
                    _drawnSelection = selection;
                }
                finally { ui.EndChild(); }
            }
            finally { ui.EndWindow(); }
        }
        finally
        {
            UiNative.ChatHover(hovered);
            ui.PopStyleRaw();
        }
    }
}
