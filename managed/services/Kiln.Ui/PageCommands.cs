// SPDX-License-Identifier: MIT
// The Kiln shell's Commands page: PR #169's command browser (bisdat, kiln#44) on the redesign of 0.2.0-dev.32.2. The commands
// the server shares with this player (kiln:commands, Kiln.Chat's CommandIndexNetwork: what this player may use, decided by
// the server, asked for on demand) in the Mods page's two panes (22 units apart, 1.18 : 1):
//  - the list book: COMMANDS and the count, the search (names, aliases, descriptions and mod names; Ctrl+F, Y) and the mod
//    picker (All, then each mod by name with its count), the note when the server shortened its list, the rows (the owning
//    mod's icon, /name, its one-line description), the range counter and Refresh in the foot, and the empty states (no world,
//    a server that does not share its list, waiting, no answer with Retry, no match);
//  - the framed detail: the mod's name over /name, the description, the aliases, each usage line with Copy and Use, the
//    arguments as facts with their choices as chips.
// No permission node, mod id or level anywhere: the mod id only groups (no id lines under names). Server text is drawn as
// sent, as plain text, never as an ImGui label. The request lifecycle is CommandBrowser's (UiEngine drives it while the shell
// shows this section: CommandBrowser.Shown); Use is CommandBrowser.Pending (the chat completion panel writes it into an empty
// chat line; Kiln never opens chat). On the rail only while the game is in a world (Listed). Without kiln.ui.widgets the
// browser as the old page drew it shows instead (ShellLegacyPages). Render thread only.
using System.Globalization;


namespace Kiln;

internal static partial class KilnShell
{
    static partial void CommandsPage(ref IKilnPage? page) => page = new PageCommands();
}

/// <summary>The Commands page's rows and mod picker for a reply, a mod and a search, made again only when one of them (or the
/// language) changes. No drawing (tests use it).</summary>
internal sealed class CommandsView
{
    private CommandIndexReply? _reply;
    private string? _mod;
    private string _search = "";
    private int _text;
    private bool _made;

    /// <summary>The reply's mods (id: a grouping key, never shown), by name.</summary>
    internal (string Id, string Name, int Count)[] Groups { get; private set; } = [];

    /// <summary>The mod picker's entries: All and the count, then each mod by name and its count.</summary>
    internal string[] Choices { get; private set; } = [];

    /// <summary>The commands the picker and the search leave, in name order.</summary>
    internal CommandIndexEntry[] Rows { get; private set; } = [];

    /// <summary>Each row's title: the server's prefix and the command's name.</summary>
    internal string[] Titles { get; private set; } = [];

    /// <summary>Makes the view for <paramref name="reply"/> (null: none yet), the mod <paramref name="mod"/> (null: all) and
    /// <paramref name="search"/>. False when nothing changed since the last call (no new arrays this frame).</summary>
    internal bool Update(CommandIndexReply? reply, string? mod, string search)
    {
        if (_made && ReferenceEquals(reply, _reply) && mod == _mod && search == _search && _text == KilnText.Generation) return false;
        (_made, _reply, _mod, _search, _text) = (true, reply, mod, search, KilnText.Generation);
        Groups = CommandBrowserModel.Groups(reply);
        Choices = [WithCount(KilnText.T("commands.all"), reply?.Commands.Length ?? 0), .. Groups.Select(g => WithCount(g.Name, g.Count))];
        Rows = [.. CommandBrowserModel.Rows(reply, mod, search)];
        var prefix = reply?.Prefix ?? "/";
        Titles = [.. Rows.Select(r => RowTitle(r, prefix))];
        return true;
    }

    /// <summary>Makes the view for the player's picks and keeps them valid: a mod the reply no longer has goes (All), and a
    /// command the rows do not have gives way to the first row. Without a reply (a Refresh waits for its answer) the picks
    /// stay as they are, for the answer.</summary>
    internal void Pick(CommandIndexReply? reply, ref string? mod, string search, ref string? selected)
    {
        Update(reply, mod, search);
        if (reply is null) return;
        if (mod is not null && !HasMod(mod))
        {
            mod = null;
            Update(reply, null, search);
        }
        if (IndexOf(selected) < 0) selected = Rows.Length > 0 ? Rows[0].Name : null;
    }

    private static string WithCount(string name, int n) => name + " (" + n.ToString(CultureInfo.CurrentCulture) + ")";

    /// <summary>Whether the reply has commands of <paramref name="mod"/>.</summary>
    internal bool HasMod(string mod)
    {
        foreach (var g in Groups)
            if (g.Id == mod) return true;
        return false;
    }

    /// <summary>The picker's entry of <paramref name="mod"/>: 0 for all, and for a mod no longer in the reply.</summary>
    internal int ModIndex(string? mod)
    {
        if (mod is null) return 0;
        var i = Array.FindIndex(Groups, g => g.Id == mod);
        return i < 0 ? 0 : i + 1;
    }

    /// <summary>The mod of the picker's entry <paramref name="index"/>; null for All (and outside the entries).</summary>
    internal string? ModAt(int index) => index >= 1 && index <= Groups.Length ? Groups[index - 1].Id : null;

    /// <summary>The row of the command named <paramref name="name"/>, or -1.</summary>
    internal int IndexOf(string? name) => name is null ? -1 : Array.FindIndex(Rows, r => r.Name == name);

    /// <summary>A row's title: <c>/name</c> with the server's prefix.</summary>
    internal static string RowTitle(CommandIndexEntry c, string prefix) => CommandBrowserModel.RowText(c, prefix);

    /// <summary>An argument as facts: <c>&lt;amount&gt; whole number 1..1000 · Optional · Default: 10</c>; a choice says Choice
    /// (its values are chips, never a sentence); text to the end of the line is said once.</summary>
    internal static string Facts(CommandIndexArgument a)
    {
        var facts = new List<string>(4) { "<" + a.Name + "> " + (a.Options.Length == 0 ? a.Kind : KilnText.T("commands.choice")) };
        if ((a.Flags & 1) != 0) facts.Add(KilnText.T("commands.optional"));
        var greedy = KilnText.T("commands.greedy");
        if ((a.Flags & 2) != 0 && !string.Equals(a.Kind, greedy, StringComparison.CurrentCultureIgnoreCase)) facts.Add(greedy);
        if (a.Default.Length > 0) facts.Add(KilnText.T("commands.default", ("value", a.Default)));
        return string.Join(" · ", facts);
    }
}

/// <summary>The Commands section of the Kiln shell.</summary>
internal sealed class PageCommands : IKilnPage
{
    /// <summary>Whether Commands is on the rail: the game is in a world (hosting or joined). Tests set it.</summary>
    internal static Func<bool> Listed = static () => Client.InGame;

    /// <summary>The focus key the shell remembers for the list (and the search over it).</summary>
    internal const string FocusList = "commands.list";

    // the list book in UI units (the Mods page's library: style.css .panelhead, .searchline, .listwindow, .listfoot)
    private const float LineX = 30, SearchTop = 108, ControlH = 47, SelectGap = 12, SelectMinW = 152, NoteTop = 168, ListTop = 168,
        ListTopNoted = 222, ListLeft = 24, ListRight = 21, FootH = 60;
    // the detail: 35 in from the frame's sides (style.css .info), the scroll rail's column, the chips
    private const float InfoX = 35, RailCol = 14, ChipPadX = 11, ChipPadY = 6, ChipGap = 8, RowGap = 12;
    private const string Icon = "icons.genericIcons.textEnabled";

    private readonly SystemDraw _d = new();
    private readonly CommandsView _view = new();
    private readonly UiScrollList _list = new();
    private readonly Dictionary<string, UiImage?> _icons = new(StringComparer.Ordinal);
    private bool _focusRow, _searchTyping;
    private string? _listed;  // the command the list showed selected last frame
    private (string? Mod, string Search) _filters = (null, "");
    private string[] _rowIds = [], _copyIds = [], _useIds = [];
    private (string[]? Choices, float S, uint Revision) _selectOf;
    private float _selectW;
    private (int First, int Last, int Count, int Text) _rangeOf = (int.MinValue, 0, 0, 0);
    private string _range = "";
    private (int Count, int Text) _countOf = (int.MinValue, 0);
    private string _count = "";
    // the detail's texts of the command shown, made when it, the prefix or the language change (not strings a frame)
    private (CommandIndexEntry? Command, string Prefix, int Text) _detailOf;
    private string _aliases = "";
    private string[] _usages = [], _facts = [];

    public ShellSection Section => ShellSection.Commands;

    public int Badge => 0;

    private static IKilnPage Legacy => ShellLegacyPages.For(ShellSection.Commands);

    // ---- IKilnPage ----

    public void Draw(UiDraw ui, ShellPageContext ctx)
    {
        if (!UiWidgets.Available)
        {
            Legacy.Draw(ui, ctx);  // an older kiln-ui.dll: the browser as the old page drew it
            return;
        }
        var d = _d.Begin(ui, ctx);
        var model = CommandBrowser.Model;
        var reply = model.Status == CommandIndexStatus.Ready ? model.Reply : null;
        Refresh(reply);
        if (ctx.WantsFocus(FocusList) || ctx.WantsDefaultFocus()) _focusRow = true;
        if (_focusRow && _view.Rows.Length == 0 && model.Status != CommandIndexStatus.Waiting) _focusRow = false;

        var c = ctx.Content;
        var listW = MathF.Floor((c.Width - d.U(PageMods.Gutter)) * PageMods.ListShare);
        DrawBook(d, ctx, new PageRect(c.X, c.Y, listW, c.Height), model, reply);
        DrawInfo(d, ctx, new PageRect(c.X + listW + d.U(PageMods.Gutter), c.Y, c.Width - listW - d.U(PageMods.Gutter), c.Height), reply);
        if (_searchTyping) ctx.HoldKeys();  // the search has the keyboard: the shell's keys wait
    }

    // Nothing of the page's own is open for Back to close: the search box and the detail pane are only where the focus is,
    // and Back never just moves the focus (GitHub kiln#182), so the shell closes. A search being typed in has Esc / B itself
    // (the box clears its term, then leaves; the shell waits: HoldKeys); X / Square clears a term from the focused box.
    public bool Back(ShellPageContext ctx) => !UiWidgets.Available && Legacy.Back(ctx);

    public void Hints(ShellHintList hints, ShellPageContext ctx)
    {
        if (!UiWidgets.Available)
        {
            Legacy.Hints(hints, ctx);
            return;
        }
        var search = KilnText.T("shell.hints.search");
        var scroll = KilnText.T("shell.hints.scroll");
        if (ctx.Device == ShellDevice.Gamepad) hints.Add(ShellHintAction.Scroll, scroll).Add(ShellHintAction.Search, search);
        else hints.Add(ShellHintAction.Search, search).Add(ShellHintAction.Scroll, scroll);
    }

    public bool Open(string target, ShellPageContext ctx) => false;

    /// <summary>Use: holds the literal words of <paramref name="usage"/> up to its first argument for the next empty chat line
    /// (CommandBrowser.Pending, ChatCompletionPanel), closes the menu and says to open chat. Nothing without chat completion
    /// (<paramref name="completion"/>), with another prefix than "/", or without a literal word.</summary>
    internal static bool Use(ShellPageContext ctx, string prefix, string usage, bool completion)
    {
        if (!CommandBrowser.Pending.Prepare(prefix, usage, completion, Environment.TickCount64)) return false;
        ctx.Close();
        UiEngine.AddToast(KilnText.T("commands.open_chat"), ToastKind.Info, 4);
        return true;
    }

    // The view for this frame: the filters as the player left them, a mod the reply no longer has dropped, a command picked.
    private void Refresh(CommandIndexReply? reply)
    {
        string? mod = CommandBrowser.Mod, selected = CommandBrowser.Selected;
        _view.Pick(reply, ref mod, CommandBrowser.Search, ref selected);
        (CommandBrowser.Mod, CommandBrowser.Selected) = (mod, selected);
        var filters = (CommandBrowser.Mod, CommandBrowser.Search);
        if (filters != _filters)
        {
            _filters = filters;
            _list.ScrollToTop();  // a new search or mod starts at its first match
        }
    }

    // ---- the list book ----

    private void DrawBook(SystemDraw d, ShellPageContext ctx, PageRect r, CommandBrowserModel model, CommandIndexReply? reply)
    {
        var ui = d.Ui;
        d.At(r.X, r.Y);
        if (!ui.BeginGamePanel("##kiln.commands.book", UiPanelStyle.Book, r.Width / d.S, r.Height / d.S)) return;
        try
        {
            d.Head(r, KilnText.T("shell.sections.commands"), reply is null ? null : CountText(reply.Commands.Length));
            Filters(d, ctx, r, reply);
            var noted = reply is { Truncated: true };
            if (noted) Note(d, r);
            var top = noted ? ListTopNoted : ListTop;
            var list = new PageRect(r.X + d.U(ListLeft), r.Y + d.U(top), r.Width - d.U(ListLeft + ListRight), Math.Max(0, r.Height - d.U(top + FootH)));
            d.At(list.X, list.Y);
            if (ui.BeginChild("##kiln.commands.rows", list.Width, list.Height, UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse))
            {
                if (reply is null || _view.Rows.Length == 0) Empty(d, list, model);
                else Rows(d, ctx, reply);
            }
            ui.EndChild();
            Foot(d, r, model, reply);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    // The search and the mod picker: they stay put while the list scrolls.
    private void Filters(SystemDraw d, ShellPageContext ctx, PageRect r, CommandIndexReply? reply)
    {
        var ui = d.Ui;
        float y = r.Y + d.U(SearchTop), x0 = r.X + d.U(LineX), x1 = r.Right - d.U(LineX);
        var choices = _view.Choices;
        if (!ReferenceEquals(_selectOf.Choices, choices) || _selectOf.S != d.S || _selectOf.Revision != d.T.Revision)
        {
            // as wide as its longest entry (.select: 13 + 16 + chevron), measured when the entries, the scale or the look change
            _selectOf = (choices, d.S, d.T.Revision);
            _selectW = d.U(SelectMinW);
            foreach (var choice in choices) _selectW = Math.Max(_selectW, d.Measure(choice, GameTextStyle.UiControl, 20).W + d.U(40));
        }
        var selectW = Math.Min(_selectW, (x1 - x0) * 0.45f);

        var search = CommandBrowser.Search;
        ui.PlaceNextWidget(x0, y, x1 - selectW - d.U(SelectGap), y + d.U(ControlH));
        if (ui.SearchField("##kiln.commands.search", ref search, KilnText.T("commands.search"))) CommandBrowser.Search = search;
        var st = ui.LastWidget;
        // (the search is remembered as the list: focusing it again would start typing)
        if (st.Focused || st.Active) ctx.Focused(FocusList);
        _searchTyping = st.Active;

        var mod = _view.ModIndex(CommandBrowser.Mod);
        ui.PlaceNextWidget(x1 - selectW, y, x1, y + d.U(ControlH));
        if (ui.Dropdown("##kiln.commands.mod", ref mod, choices)) CommandBrowser.Mod = _view.ModAt(mod);
        Refresh(reply);  // this frame's list shows the new matches
    }

    // The server shortened its list to fit: one line in the warning's colour, with its mark.
    private static void Note(SystemDraw d, PageRect r)
    {
        float x0 = r.X + d.U(LineX), x1 = r.Right - d.U(LineX), y = r.Y + d.U(NoteTop);
        d.Diamond(x0 + d.U(6), y + d.Line(GameTextStyle.UiSecondary, 17) / 2, d.U(9), d.C(UiToken.Warn));
        d.Paragraph(x0 + d.U(20), y, x1 - x0 - d.U(20), KilnText.T("commands.truncated"), GameTextStyle.UiSecondary, 17, UiToken.Warn, maxLines: 2,
            lineGap: 1.2f);
    }

    private void Rows(SystemDraw d, ShellPageContext ctx, CommandIndexReply reply)
    {
        var ui = d.Ui;
        var rows = _view.Rows;
        var titles = _view.Titles;
        _list.Selected = _view.IndexOf(CommandBrowser.Selected);
        // brought into view when focused, or picked elsewhere (a remembered pick at the open, a search, the first row)
        if (_focusRow || CommandBrowser.Selected != _listed) _list.Reveal();
        if (!_list.Begin(ui, "kiln.commands.list", rows.Length, d.T.Metric(UiMetric.LibraryRow))) return;
        Ids(rows.Length);
        var focused = false;
        foreach (var i in _list.Visible)
        {
            if ((uint)i >= (uint)rows.Length) break;
            var row = rows[i];
            if (_focusRow && _searchTyping) _focusRow = false;  // never taken from the search box being typed in
            if (_focusRow && i == _list.Selected)
            {
                ui.FocusKeyboardHere();
                _focusRow = false;
            }
            var content = new UiRowContent { Title = titles[i], Subtitle = row.Description, Icon = IconOf(row.ModId) };
            if (ui.ListRow(_rowIds[i], content, new UiWidgetOptions { Selected = i == _list.Selected })) _list.Selected = i;
            if (ui.LastWidget.Focused) focused = true;
        }
        _list.End();
        if (_list.Selected >= 0 && _list.Selected < rows.Length) CommandBrowser.Selected = rows[_list.Selected].Name;
        _listed = CommandBrowser.Selected;
        if (focused || _list.Focused) ctx.Focused(FocusList);
    }

    // A row's picture: the owning mod's icon where this game has that Kiln mod, else Kiln's emblem (made once per mod).
    private UiImage? IconOf(string modId)
    {
        if (_icons.TryGetValue(modId, out var image)) return image;
        if (_icons.Count >= 128) _icons.Clear();
        try { image = ModIcons.Image(modId == "kiln" ? ModIcons.Default("kiln") : ModIcons.Of(modId)); }
        catch (Exception) { image = null; }
        _icons[modId] = image;
        return image;
    }

    // The controls' ids, made once for as many rows as a list has had (512 at most: the protocol's cap).
    private void Ids(int n)
    {
        if (n <= _rowIds.Length) return;
        n = Math.Max(n, _rowIds.Length * 2);
        _rowIds = [.. Enumerable.Range(0, n).Select(k => "##kiln.commands.r" + k)];
    }

    // No rows: no world, a server without the list, waiting, no answer (with Retry), or no match.
    private static void Empty(SystemDraw d, PageRect r, CommandBrowserModel model)
    {
        // UiKit's empty state (the one mods draw): the words, and Retry after no answer
        var words = KilnText.T(CommandBrowserModel.EmptyKey(model.Status));
        var retry = model.Status == CommandIndexStatus.NoAnswer ? KilnText.T("commands.retry") + "##kiln.commands.retry" : null;
        var now = Environment.TickCount64;
        if (d.Kit.EmptyState(new UiRect(r.X, r.Y, r.Width, r.Height), words, null, retry, new UiWidgetOptions { Disabled = !model.CanRefresh(now) }))
            model.Refresh(now, CommandBrowser.Ask);
    }

    // The range counter on the left, Refresh (Retry after no answer) on the right: greyed for 2 s after each request.
    private void Foot(SystemDraw d, PageRect r, CommandBrowserModel model, CommandIndexReply? reply)
    {
        var ui = d.Ui;
        var y = r.Bottom - d.U(FootH);
        float x0 = r.X + d.U(LineX), x1 = r.Right - d.U(LineX);
        var mid = d.Kit.BookFoot(new UiRect(x0, y, x1 - x0, d.U(FootH)), reply is null ? null : Range());  // UiKit's book foot
        if (model.Status is CommandIndexStatus.NoWorld or CommandIndexStatus.Unsupported) return;  // nothing to ask
        var now = Environment.TickCount64;
        var label = KilnText.T(model.Status == CommandIndexStatus.NoAnswer ? "commands.retry" : "commands.refresh");
        var bw = d.Measure(label, GameTextStyle.UiButton).W + d.U(2 * d.T.Metric(UiMetric.ButtonEdge) + 16);
        var bh = d.U(d.T.Metric(UiMetric.ButtonHeight) * 0.8f);
        ui.PlaceNextWidget(x1 - bw, mid - bh / 2, x1, mid + bh / 2);
        if (ui.ActionButton(label + "##kiln.commands.refresh", UiButtonKind.Secondary,
                new UiWidgetOptions { Compact = true, Disabled = !model.CanRefresh(now) }))
            model.Refresh(now, CommandBrowser.Ask);
    }

    // "12–19 of 46", made again only when what it says changed (not a string a frame).
    private string Range()
    {
        int first = -1, last = -1, n = _view.Rows.Length;
        if (n > 0) (first, last) = (_list.Visible.First, _list.Visible.Last);
        var of = (first, last, n, KilnText.Generation);
        if (of != _rangeOf) (_rangeOf, _range) = (of, ModsRules.RangeText(first, last, n));
        return _range;
    }

    private string CountText(int n)
    {
        var of = (n, KilnText.Generation);
        if (of != _countOf) (_countOf, _count) = (of, KilnText.Plural("commands.count", n));
        return _count;
    }

    // ---- the detail ----

    private void DrawInfo(SystemDraw d, ShellPageContext ctx, PageRect r, CommandIndexReply? reply)
    {
        var ui = d.Ui;
        d.At(r.X, r.Y);
        if (!ui.BeginGamePanel("##kiln.commands.info", UiPanelStyle.Framed, r.Width / d.S, r.Height / d.S)) return;
        try
        {
            var index = _view.IndexOf(CommandBrowser.Selected);
            if (reply is null || index < 0)
            {
                var y0 = d.InfoTop(r, Icon, KilnText.T("commands.detail.caption"), KilnText.T("shell.sections.commands"));
                if (reply is not null)  // a list without a pick (no match); without a list the book says why
                    d.Paragraph(r.X + d.U(InfoX), y0, r.Width - d.U(2 * InfoX), KilnText.T("commands.detail.pick"), GameTextStyle.UiBody, 24,
                        UiToken.Sub, maxLines: 6, lineGap: 1.36f);
                return;
            }
            var command = _view.Rows[index];
            var y = d.InfoTop(r, Icon, command.ModName, _view.Titles[index]);
            float x0 = r.X + d.U(InfoX), x1 = r.Right - d.U(InfoX - RailCol);
            var bottom = d.FootBottom(r);
            d.At(x0, y);
            if (ui.BeginChild("##kiln.commands.detail", x1 - x0, Math.Max(d.U(40), bottom - y), UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar))
                Detail(d, ctx, reply, command);
            ui.EndChild();
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    // The detail's body in its scrolling region: the description, the aliases, the usage lines with Copy and Use, the
    // arguments.
    private void Detail(SystemDraw d, ShellPageContext ctx, CommandIndexReply reply, CommandIndexEntry command)
    {
        var ui = d.Ui;
        var c = ui.Cursor;
        float x0 = c.WindowX, x1 = c.WindowX + c.WindowWidth - d.U(RailCol), y = c.WindowY - c.ScrollY;
        var w = x1 - x0;
        var prefix = reply.Prefix;
        DetailTexts(command, prefix);
        if (command.Description.Length > 0)
            y += d.Paragraph(x0, y, w, command.Description, GameTextStyle.UiBody, 24, UiToken.Sub, lineGap: 1.36f) + d.U(SystemDraw.InfoSectionGap);
        if (command.Aliases.Length > 0)
        {
            y = d.Divider(x0, x1, y, KilnText.T("commands.aliases"));
            y += d.Paragraph(x0, y, w, _aliases, GameTextStyle.UiControl, 21, UiToken.Ink) + d.U(6);
        }
        // operation 2 with no candidates is safe while the menu owns input and answers unavailable when completion is off: the
        // effective native switch (environment overrides included), without a new ABI
        var completion = UiNative.ChatCandidates(false, false);
        if (command.Usage.Length > 0) y = d.Divider(x0, x1, y, KilnText.T("commands.usage"));
        UsageIds(command.Usage.Length);
        var copy = KilnText.T("commands.copy");
        var use = KilnText.T("commands.use");
        var bh = d.U(d.T.Metric(UiMetric.ButtonHeight) * 0.8f);
        float Bw(string label) => d.Measure(label, GameTextStyle.UiButton).W + d.U(2 * d.T.Metric(UiMetric.ButtonEdge) + 16);
        float copyW = Bw(copy), useW = Bw(use), gap = d.U(8);
        for (var i = 0; i < command.Usage.Length; i++)
        {
            var usage = command.Usage[i];
            var room = w - copyW - useW - 2 * gap - d.U(RowGap);
            var th = d.Paragraph(x0, y + (bh - d.Line(GameTextStyle.UiControl, 21)) / 2, room, _usages[i], GameTextStyle.UiControl, 21, UiToken.Ink,
                lineGap: 1.25f);
            var bx = x1 - useW;
            ui.PlaceNextWidget(bx, y, bx + useW, y + bh);
            var enabled = completion && PendingCommandUse.LiteralPrefix(prefix, usage).Length > 0;
            if (ui.ActionButton(use + _useIds[i], UiButtonKind.Secondary, new UiWidgetOptions { Compact = true, Disabled = !enabled }) && enabled)
                Use(ctx, prefix, usage, completion);
            bx -= gap + copyW;
            ui.PlaceNextWidget(bx, y, bx + copyW, y + bh);
            if (ui.ActionButton(copy + _copyIds[i], UiButtonKind.Secondary, new UiWidgetOptions { Compact = true }))
                UiEngine.AddToast(KilnText.T(CommandBrowser.Copy(prefix, usage) ? "commands.copied" : "commands.copy_failed"), ToastKind.Info, 4);
            y += Math.Max(th, bh) + d.U(RowGap);
        }
        if (command.Usage.Length > 0 && (!completion || prefix != "/"))
            y += d.Paragraph(x0, y, w, KilnText.T("commands.use_disabled"), GameTextStyle.UiSecondary, 18, UiToken.Muted, lineGap: 1.25f) + d.U(6);
        if (command.Arguments.Length > 0) y = d.Divider(x0, x1, y + d.U(4), KilnText.T("commands.arguments"));
        for (var k = 0; k < command.Arguments.Length; k++)
        {
            var a = command.Arguments[k];
            y += d.Paragraph(x0, y, w, _facts[k], GameTextStyle.UiControl, 21, UiToken.Ink, lineGap: 1.25f) + d.U(4);
            if (a.Description.Length > 0)
                y += d.Paragraph(x0, y, w, a.Description, GameTextStyle.UiSecondary, 19, UiToken.Sub, lineGap: 1.3f) + d.U(4);
            if (a.Options.Length > 0) y = Chips(d, a.Options, x0, x1, y + d.U(4));
            y += d.U(RowGap);
        }
        // the region's height: an empty item at the end (the drawing above places no items of its own)
        d.At(x0, y);
        ui.Selectable("##kiln.commands.end", false, 1, 1, UiSelectableFlags.Disabled);
        var after = ui.Cursor;
        d.ScrollRail(x1 + d.U(RailCol - 6), c.WindowY + d.U(6), c.WindowY + c.WindowHeight - d.U(6), after.ScrollY, after.ScrollMaxY);
    }

    // A choice's values as chips, wrapped across the width: the field's ground and edge, the value in the control's type.
    private static float Chips(SystemDraw d, string[] options, float x0, float x1, float y)
    {
        var h = d.Line(GameTextStyle.UiControl, 19) + d.U(2 * ChipPadY);
        var x = x0;
        foreach (var o in options)
        {
            var text = d.Fit(o, GameTextStyle.UiControl, 19, x1 - x0 - d.U(2 * ChipPadX));
            var cw = d.Measure(text, GameTextStyle.UiControl, 19).W + d.U(2 * ChipPadX);
            if (x > x0 && x + cw > x1)
            {
                x = x0;
                y += h + d.U(ChipGap);
            }
            d.Rect(x, y, x + cw, y + h, d.C(UiToken.Field));
            d.Rect(x, y, x + cw, y + h, d.C(UiToken.FieldEdge), d.U(1));
            d.Text(x + d.U(ChipPadX), y + d.U(ChipPadY), text, GameTextStyle.UiControl, 19, UiToken.Ink);
            x += cw + d.U(ChipGap);
        }
        return y + h + d.U(4);
    }

    private void DetailTexts(CommandIndexEntry command, string prefix)
    {
        var of = (command, prefix, KilnText.Generation);
        if (ReferenceEquals(_detailOf.Command, command) && _detailOf.Prefix == prefix && _detailOf.Text == of.Generation) return;
        _detailOf = of;
        _aliases = string.Join(", ", command.Aliases.Select(a => prefix + a));
        _usages = [.. command.Usage.Select(u => prefix + u)];
        _facts = [.. command.Arguments.Select(CommandsView.Facts)];
    }

    private void UsageIds(int n)
    {
        if (n <= _copyIds.Length) return;
        n = Math.Max(n, 12);  // the protocol's cap on usage lines
        _copyIds = [.. Enumerable.Range(0, n).Select(k => "##kiln.commands.copy" + k)];
        _useIds = [.. Enumerable.Range(0, n).Select(k => "##kiln.commands.use" + k)];
    }
}
