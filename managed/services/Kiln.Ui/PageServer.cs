// SPDX-License-Identifier: MIT
// The Kiln shell's Server page (lane C4, plates 04 and 14): the world this game is in (who hosts it, its name, Kiln's
// handshake state), the players of a hosted world, the round trip, the mod sync (content and synced configs), the server's
// warnings and mods; on the right the server windows: the player's switches (every server, this server), the windows the
// server offers, and the chosen one opened in a dialog over the shell (Kiln.Blocks draws its rows, ServerSection). The
// network's counters, channels, admission and the replication inspector moved to Tools > Status; a shroudlink server's own
// menus ("Server menus") open in the same dialog. Without kiln.ui.widgets
// today's Server section shows instead. Render thread only.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

namespace Kiln;

internal static partial class KilnShell
{
    static partial void ServerPage(ref IKilnPage? page) => page = new PageServer();

    // the header's world name: the server this game joined, or the one it hosts
    static partial void WorldName(ref string? name) => name = PageServer.WorldNameNow();
}

/// <summary>The Server page.</summary>
internal sealed class PageServer : IKilnPage
{
    private readonly SystemDraw _d = new();
    private ServerView _view = new();
    private long _readAt = long.MinValue;
    private volatile string? _choice; // the offered window the inspector shows (its key)
    private bool _reveal;             // bring the chosen row into view once (the page opened, Open asked, its window went)
    private bool _focusChoice;        // Open asked for a window, or the focused row's window went: the chosen row takes the focus
    private string? _focusedRow;      // the offered window whose row had the keyboard and controller focus last frame
    private bool _onSwitch, _onOpen;  // ... or the switch over the list, or the Open button under it, had it
    private bool _dialog, _dialogAppearing;
    private bool _menus;              // the dialog shows the shroudlink server's own menus, not a server window
    private float _dialogRows, _titleH; // the open window's rows' and title's heights last frame (the dialog's size)
    // plate 14 (style.css .dialog, .winhead, .dialog h2, .dialog .actions), in units: 635 wide, padded 24 / 38 / 32; the
    // head row (the mark, the kicker, the close square) 34 high; the title 22 under it at 38 units, 12 over the rows; the
    // foot 24 under the rows: a rule, 19, the buttons (49)
    private const float DialogW = 635, PadTop = 24, PadSide = 38, PadBottom = 32, HeadH = 34, TitleTop = 22, TitleSize = 38, TitleUnder = 12;
    private const float FootGap = 24, FootPad = 19, ButtonH = 49;
    private bool _hasFoot;                     // the open window's page had buttons last frame
    private bool _typedBefore;                 // a field of the dialog had the keyboard last frame
    // the sizes the player gave the dialog (kiln#185, ServerDialogSize): per window key, in units (null: none, the default);
    // the grip held now, the window it resizes, whether the pointer moved far enough to resize, the pointer and the dialog's
    // size in pixels when it was pressed, and the left button last frame
    private readonly Dictionary<string, (float W, float H)?> _sizes = new(StringComparer.Ordinal);
    private ServerDialogSize.Edge _grip;
    private string? _gripKey;
    private bool _gripMoved;
    private (float X, float Y, float W, float H) _gripFrom;
    private bool _heldBefore;
    private ulong _lastFrame;

    public ShellSection Section => ShellSection.Server;

    public int Badge => 0;

    /// <summary>Tests and the preview: these facts instead of Kiln's network.</summary>
    internal static Func<ServerFacts>? FactsForTests;

    /// <summary>Tests and the preview: the dialog of window <paramref name="key"/> shown, as the button opens it.</summary>
    internal void ShowDialog(string key) => OpenDialog(UiEngine.DrawContext, key);

    /// <summary>The preview: the key of the window the Open button opens.</summary>
    internal string? ChoiceForTests => _choice;

    /// <summary>The key of the offered window currently chosen on this page (any thread).</summary>
    internal string? Choice => _choice;

    /// <summary>Clears in-memory Server page selection state on profile change or restart.</summary>
    internal void ResetSession() => _choice = null;

    /// <summary>Tests: clear the chosen window key between test cases.</summary>
    internal void ResetChoiceForTests() => ResetSession();

    // ---- the facts ----

    /// <summary>What Kiln's network says now (the server link, the hosted world's connections, the sync).</summary>
    internal static ServerFacts ReadFacts()
    {
        var st = Network.Status;
        var srv = Network.Server;
        var advert = Network.ServerAdvert;
        var peers = new List<ServerPeerFact>();
        string? name = advert?.ServerName;
        if (st.ServerRole)
        {
            foreach (var p in Network.Peers)
                if (!p.IsLab) peers.Add(new ServerPeerFact(p.Name, p.State, (p.Id & 0x7F) == 0, p.RoundTrip, p.KilnVersion, p.Mods.Count));
            name = Network.ServerName ?? name;
        }
        var f = new ServerFacts
        {
            NetworkOn = st.Available, ServerRole = st.ServerRole, ClientRole = st.ClientRole, Link = srv?.State, ServerName = name,
            ServerKiln = advert?.Kiln ?? srv?.KilnVersion, OwnKiln = Game.KilnVersion, RoundTrip = srv?.RoundTrip, Warnings = srv?.Warnings ?? [],
            ServerMods = srv?.Mods.Select(m => (m.Id, m.Version)).ToArray() ?? [], Peers = peers,
        };
        return WithSync(f);
    }

    // Kiln.Content (content sync) may be absent: the page goes without its line
    private static ServerFacts WithSync(ServerFacts f)
    {
        try
        {
            return Sync(f);
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or MissingMethodException)
        {
            return f;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static ServerFacts Sync(ServerFacts f)
    {
        var cs = ContentSync.Status;
        return f with
        {
            Content = cs.State, ContentApplied = cs.Applied, ContentErrors = cs.Errors, ContentDetail = cs.Detail ?? "",
            ConfigsReceived = ConfigSync.LastReceived is { } r ? r.Configs : null, ConfigsUsed = ConfigSync.ServerConfigs,
        };
    }

    private static long _worldAt = long.MinValue;
    private static string? _world;

    /// <summary>The world's name for the shell's header (read at most twice a second), or null.</summary>
    internal static string? WorldNameNow()
    {
        var now = Environment.TickCount64;
        if (_worldAt != long.MinValue && now - _worldAt < 500) return _world;
        _worldAt = now;
        if (FactsForTests?.Invoke() is { } f) return _world = f.ServerName;
        try
        {
            var st = Network.Status;
            _world = st.ServerRole ? Network.ServerName : Network.Server is { State: not NetPeerState.Closed } ? Network.ServerAdvert?.ServerName : null;
            if (string.IsNullOrWhiteSpace(_world)) _world = null;
        }
        catch (Exception)
        {
            _world = null;  // Kiln.Network not started (the main menu of an early start)
        }
        return _world;
    }

    private static string? ModName(string id)
    {
        foreach (var m in ModCatalog.Snapshot(TimeSpan.FromSeconds(2)).AllParts())
            if (string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)) return m.Name;
        return null;
    }

    // ---- the shell's calls ----

    public void Draw(UiDraw ui, ShellPageContext ctx)
    {
        if (!UiWidgets.Available)
        {
            ShellLegacyPages.For(Section).Draw(ui, ctx);
            return;
        }
        var d = _d.Begin(ui, ctx);
        // a frame without this page (another section, the menu closed) closes the dialog and the server's window
        var away = ui.FrameNumber > _lastFrame + 1;
        if (away || _lastFrame == 0) _reveal = true;  // the page opens: the chosen window's row in view
        if (away)
        {
            if (_dialog) CloseDialog(ui);
            _focusedRow = null;
            _onSwitch = _onOpen = false;
        }
        _lastFrame = ui.FrameNumber;
        var now = Environment.TickCount64;
        if (_readAt == long.MinValue || now - _readAt > 400)
        {
            _readAt = now;
            try { _view = ServerModel.Build(FactsForTests?.Invoke() ?? ReadFacts(), ModName); }
            catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException or MissingMethodException)
            {
                _view = ServerModel.Build(new ServerFacts(), ModName);  // no Kiln.Network here
            }
        }
        var windows = ServerSection.State?.Invoke();
        var split = SystemSplit.Of(ctx.Content, d.S);
        DrawBook(d, split.Book);
        DrawInfo(d, split.Info, windows);
        if (_dialog) DrawDialog(d, windows);
        // a plain ImGui field of the server's window or menus has the keyboard (a masked field, a shroudlink input: not
        // game-look widgets, whose Esc / B the shell already leaves to them): Escape, Q / E are the field's, not the shell's
        var typing = ServerSection.Typing?.Invoke(ui.FrameNumber) == true || (_dialog && UiWidgets.Input.TextActive);
        if (_dialog) DialogKeys(ui, ctx, typing);
        else if (typing) ctx.HoldKeys();
        _typedBefore = typing;
    }

    // The dialog is over the page as the shell's confirmation is (ModalUp): the keys are its own. While it shows the page
    // holds the shell's keys (Q / E, LB / RB, the letters and the shell's Back: the sections never change under it) and
    // closes it on its own Back (Esc / B), unless that press was a field's, a drop-down's, the confirmation's or a link's
    // question's. On a kiln.ui without the Back claim the shell's Back closes it (Back below), as before.
    private void DialogKeys(UiDraw ui, ShellPageContext ctx, bool typing)
    {
        bool claim;
        unsafe { claim = UiNative.ClaimBackSlot != null; }
        if (!claim)
        {
            if (typing) ctx.HoldKeys();
            return;
        }
        ctx.HoldKeys();
        var escape = ui.KeyPressed(UiKey.Escape);
        var padB = ui.KeyPressed(UiKey.GamepadB);
        var mouseBack = ui.MouseBackPressed();
        if ((escape || padB || mouseBack) && ServerDialogKeys.Closes(escape, padB, typing, _typedBefore, UiWidgets.HeldBack(ui.FrameNumber),
                ctx.ModalUp, UrlPromptDialog.WaitingHosts().Count > 0, mouseBack))
            CloseDialog(ui);
    }

    public bool Back(ShellPageContext ctx)
    {
        if (!UiWidgets.Available || !_dialog) return false;
        CloseDialog(_d.Ui);
        return true;
    }

    public void Hints(ShellHintList hints, ShellPageContext ctx)
    {
        if (!UiWidgets.Available) return;
        // the shell's own Sections, Choose and Back (Back closes the dialog first)
    }

    public bool Open(string target, ShellPageContext ctx)
    {
        // "window:<key>": that server window chosen (the player opens it)
        if (!target.StartsWith("window:", StringComparison.Ordinal)) return false;
        _choice = target["window:".Length..];
        _reveal = _focusChoice = true;
        return true;
    }

    // ---- the book ----

    private void DrawBook(SystemDraw d, PageRect b)
    {
        var ui = d.Ui;
        var v = _view;
        ui.PlaceNextWidget(b.X, b.Y, b.Right, b.Bottom);
        if (!ui.BeginGamePanel("##kiln.server.book", UiPanelStyle.Book)) return;
        try
        {
            var top = d.Head(b, KilnText.T("serverpage.title"), v.Counter);
            d.At(b.X + d.U(1), top);
            var open = ui.BeginChild("##kiln.server.body", b.Width - d.U(2), Math.Max(d.U(40), b.Bottom - top - d.U(24)), UiChildFlags.NavFlattened,
                UiWindowFlags.NoScrollbar | UiWindowFlags.NoBackground);
            try
            {
                if (open) Body(d, v);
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

    private void Body(SystemDraw d, ServerView v)
    {
        var ui = d.Ui;
        var c = ui.Cursor;
        var top = c.WindowY - c.ScrollY;
        float x0 = c.WindowX + d.U(31), x1 = c.WindowX + c.WindowWidth - d.U(31);
        var y = d.Divider(x0, x1, top, KilnText.T("serverpage.connected"));
        // style.css .serverhero (margin 22 over, 25 under), .stats (38 under, less the divider's own lead)
        y = Hero(d, v, x0, x1, y + d.U(8)) + d.U(29);
        y = Stats(d, v, x0, x1, y) + d.U(21);
        if (v.Warnings.Count > 0)
        {
            y = d.Divider(x0, x1, y, KilnText.T("serverpage.warnings")) + d.U(4);
            foreach (var w in v.Warnings.Take(8))
                y += d.Paragraph(x0, y, x1 - x0, w, GameTextStyle.UiControl, 20, UiToken.Warn, maxLines: 3) + d.U(10);
        }
        if (v.PlayersKnown)
        {
            y = d.Divider(x0, x1, y, KilnText.T("serverpage.players"), KilnText.Plural("serverpage.online", v.Players.Count));
            foreach (var p in v.Players) y = PlayerRow(d, p, x0, x1, y);
        }
        if (v.Mods.Count > 0)
        {
            y = d.Divider(x0, x1, y + d.U(14), KilnText.T("serverpage.mods"), v.Mods.Count.ToString(System.Globalization.CultureInfo.CurrentCulture));
            // the server says how many mods it has: only the rows in view are measured and drawn
            float view0 = c.WindowY, view1 = c.WindowY + c.WindowHeight, row = d.U(42);
            foreach (var (name, version) in v.Mods)
                y = y + row > view0 && y < view1 ? d.Pair(x0, x1, y, name, version, UiToken.Sub) : y + row;
        }
        if (v.Sync.Count > 0)
        {
            y = d.Divider(x0, x1, y + d.U(14), KilnText.T("serverpage.sync_caption"));
            foreach (var (k, val, tone) in v.Sync) y = d.Pair(x0, x1, y, k, val, Ink(tone));
        }
        // the shroudlink server's own menus (its addon's cooperative ABI): their entries and windows in the dialog, as the old
        // Mods page's "shroudlink menus" showed them
        if (ShroudlinkMenu.Available || ShroudlinkMenu.Open)
        {
            y = d.Divider(x0, x1, y + d.U(14), KilnText.T("serverpage.menus.caption"));
            y += d.Paragraph(x0, y + d.U(6), x1 - x0, KilnText.T("serverpage.menus.text"), GameTextStyle.UiBody, 22, UiToken.Sub, maxLines: 3,
                lineGap: 1.36f) + d.U(18);
            d.At(x0, y);
            if (ui.ActionButton(KilnText.T("serverpage.menus.open") + "##kiln.server.menus", UiButtonKind.Secondary)) OpenMenus();
            y += d.U(49);
        }
        d.At(x0, y + d.U(24));
        ui.Selectable("##kiln.server.end", false, 1, 1, UiSelectableFlags.Disabled);
        var after = ui.Cursor;
        d.ScrollRail(c.WindowX + c.WindowWidth - d.U(12), c.WindowY + d.U(6), c.WindowY + c.WindowHeight - d.U(6), after.ScrollY, after.ScrollMaxY);
    }

    private static UiToken Ink(UiTone t) => t switch
    {
        UiTone.Ok => UiToken.Ok, UiTone.Info => UiToken.Info, UiTone.Warn => UiToken.Warn, UiTone.Bad => UiToken.Bad, _ => UiToken.Sub,
    };

    // style.css .serverhero: a 154x116 picture, the caption, the name, the line under it, the state badge on the right
    private static float Hero(SystemDraw d, ServerView v, float x0, float x1, float y)
    {
        float pw = d.U(154), ph = d.U(116);
        // Give the world name the picture's column before shortening it beside the state badge.
        if (d.Measure(v.Title, GameTextStyle.UiWindowTitle, 43).W + pw + d.U(29) + d.BadgeWidth(v.State) > x1 - x0)
            pw = 0;
        // the game's own picture of a base (its main menu's tile), else the server's icon
        if (pw > 0 && !d.Icon("menu.menuTiles.bases.texture", x0 + (pw - ph) / 2, y, ph, Color.White))
        {
            var icon = d.U(84);
            d.IconOr(v.Kind == ServerKind.Hosting ? "icons.genericIcons.privateGame" : "icons.genericIcons.dedicatedServer",
                x0 + (pw - icon) / 2, y + (ph - icon) / 2, icon, d.C(UiToken.Trim, 0.9f));
        }
        var tx = pw > 0 ? x0 + pw + d.U(13) : x0;
        var badgeLeft = d.Badge(x1, y + ph / 2, v.State, v.StateTone);
        var room = badgeLeft - d.U(16) - tx;
        var ch = d.Line(GameTextStyle.UiCaption, 16);
        var th = d.Line(GameTextStyle.UiWindowTitle, 43);
        var sh = d.Line(GameTextStyle.UiBody, 24);
        var block = ch + d.U(5) + th + (v.Sub is null ? 0 : d.U(5) + sh);
        var ty = y + (ph - block) / 2;
        // style.css .cap: the hero's caption in the secondary ink (the gold is the section heads' and the inspector's)
        d.Text(tx, ty, d.Fit(Caps(v.Caption), GameTextStyle.UiCaption, 16, room), GameTextStyle.UiCaption, 16, UiToken.Sub);
        ty += ch + d.U(5);
        d.Text(tx, ty, d.Fit(v.Title, GameTextStyle.UiWindowTitle, 43, room), GameTextStyle.UiWindowTitle, 43);
        ty += th + d.U(5);
        if (v.Sub is not null) d.Text(tx, ty, d.Fit(v.Sub, GameTextStyle.UiBody, 24, room), GameTextStyle.UiBody, 24, UiToken.Muted);
        return y + ph;
    }

    private static string Caps(string text) => text.ToUpper(System.Globalization.CultureInfo.CurrentCulture);

    // style.css .stats: three columns on the sunken strip (#242938 between two rules), each a caption over a value
    // (17 units of padding, the caption at 14, the value at 26 five units under it)
    private static float Stats(SystemDraw d, ServerView v, float x0, float x1, float y)
    {
        var h = d.U(104);
        d.Rect(x0, y, x1, y + h, d.C(UiToken.ListBottom));
        d.Rule(x0, x1, y, UiToken.Rule, 0.9f);
        d.Rule(x0, x1, y + h - d.U(1), UiToken.Rule, 0.9f);
        var n = Math.Max(1, v.Stats.Count);
        var w = (x1 - x0) / n;
        // a column narrower than its words takes smaller ones, one size for all columns, before it cuts them
        var room = w - d.U(24);
        float caps = 14, values = 26;
        foreach (var (cap, value) in v.Stats)
        {
            caps = Math.Min(caps, TextFit.SizeFor(d.Measure(Caps(cap), GameTextStyle.UiCaption, 14).W, room, 14, 11));
            values = Math.Min(values, TextFit.SizeFor(d.Measure(value, GameTextStyle.UiListName, 26).W, room, 26, 19));
        }
        for (var i = 0; i < v.Stats.Count; i++)
        {
            var (cap, value) = v.Stats[i];
            var cx = x0 + i * w + d.U(12);
            d.Text(cx, y + d.U(26), d.Fit(Caps(cap), GameTextStyle.UiCaption, caps, room), GameTextStyle.UiCaption, caps, UiToken.Sub);
            d.Text(cx, y + d.U(52), d.Fit(value, GameTextStyle.UiListName, values, room), GameTextStyle.UiListName, values);
        }
        return y + h;
    }

    // style.css .player: 72 units, the shield (#cfc2a7), the name, the role, the round trip on the right
    private static float PlayerRow(SystemDraw d, ServerPlayerRow p, float x0, float x1, float y)
    {
        var h = d.U(72);
        var cy = y + h / 2;
        d.IconOr("icons.genericIcons.protectionShield", x0, cy - d.U(12.5f), d.U(25), d.C(UiToken.SelectedBar, 0.9f));
        var (lw, lh) = d.Measure(p.Latency, GameTextStyle.UiControl, 20);
        d.Text(x1, cy - lh / 2, p.Latency, GameTextStyle.UiControl, 20, UiToken.Sub, TextAlign.Right);
        var nx = x0 + d.U(40);
        var (_, nh) = d.Measure("Ag", GameTextStyle.UiListName, 24);
        var name = d.Fit(p.Name, GameTextStyle.UiListName, 24, (x1 - lw - nx) * 0.55f);
        var (nw, _) = d.Measure(name, GameTextStyle.UiListName, 24);
        d.Text(nx, cy - nh / 2, name, GameTextStyle.UiListName, 24);
        var rx = nx + Math.Max(d.U(100), nw) + d.U(15);
        d.Text(rx, cy - lh / 2, d.Fit(p.Role, GameTextStyle.UiControl, 20, x1 - lw - rx - d.U(16)), GameTextStyle.UiControl, 20, UiToken.Sub);
        d.Rule(x0, x1, y + h - d.U(1), UiToken.Rule, 0.6f);
        return y + h;
    }

    // ---- the inspector: the server windows ----

    private void DrawInfo(SystemDraw d, PageRect r, ServerWindowsState? state)
    {
        var ui = d.Ui;
        ui.PlaceNextWidget(r.X, r.Y, r.Right, r.Bottom);
        if (!ui.BeginGamePanel("##kiln.server.info", UiPanelStyle.Framed)) return;
        try
        {
            InfoBody(d, r, state);
        }
        finally
        {
            ui.EndGamePanel();
        }
    }

    private const float SwitchH = 78, RowH = 52, RingRoom = 6;
    private const float SwitchTrack = 64;  // the switch itself and the gap to its word (native widgets_state.h kToggleW, kToggleGap)
    private const float SwitchEdge = 12, SwitchWordLeast = 16;  // the gap before the switch with its 8 units to the edge; the word's least size
    private const int TextLines = 4, ReasonLines = 6, ListRows = 4;

    // What the inspector keeps over the switches and the list, from all of it down. The motif goes first (as on the Keys page):
    // when the text is not whole with it, or the list neither fits nor shows ListRows rows. The rest goes only where the switches
    // and one row do not fit otherwise (a large Kiln size: the shell's smallest canvas is 720 units high), what says least
    // first; the caption and the switches' own two lines always stay. Lines: the text's lines a step asks for at the least.
    private readonly record struct Keep(bool Motif, bool Heading, bool Permissions, int Lines, float TextSize = 24);

    // a window is chosen: the text only says the server offers it, the heading's name is on the Open button and the row too
    private static readonly Keep[] SqueezeChosen =
        [new(true, true, true, TextLines), new(false, true, true, 1), new(false, true, true, 0), new(false, false, true, 0), new(false, false, false, 0)];

    // none is: the text says why (the switches are off, nothing is offered), the heading only repeats the caption. It is made
    // smaller before it is cut
    private static readonly Keep[] SqueezeNone =
        [new(true, true, true, ReasonLines), new(false, true, true, ReasonLines), new(false, false, true, ReasonLines), new(false, false, false, ReasonLines),
         new(false, false, false, ReasonLines, 19), new(false, false, false, 0, 19)];

    private void InfoBody(SystemDraw d, PageRect r, ServerWindowsState? state)
    {
        var ui = d.Ui;
        float x0 = r.X + d.U(35), x1 = r.Right - d.U(35), width = x1 - x0;
        var windows = state?.Windows ?? [];
        // the choice is a key, not a place: when its window went, one that is there takes it (brought into view); an empty
        // list keeps it (a window Open asked for before the server's list came)
        if (windows.Count > 0 && (_choice is null || windows.All(w => w.Key != _choice)))
        {
            if (_choice is not null) _reveal = true;
            _focusChoice = false;
            _choice = windows[0].Key;
        }
        // the focused row's window went: the chosen row takes the focus, or the next press of a direction would start anywhere
        var focusedRow = _focusedRow;
        if (focusedRow is not null && windows.Count > 1 && windows.All(w => w.Key != focusedRow)) _focusChoice = true;
        if (!_dialog) _focusedRow = null;  // WindowRow sets it again; under the dialog it is where the focus returns to
        if (windows.Count == 1) _focusChoice = false;  // no list: no row to focus
        var chosen = windows.FirstOrDefault(w => w.Key == _choice);
        var server = _view.Kind == ServerKind.None ? null : _view.Title;
        string heading, text;
        if (state is null)
        {
            heading = KilnText.T("serverpage.windows.title");
            text = KilnText.T("server_windows.none_server");
        }
        else if (chosen.Key is not null)
        {
            heading = chosen.Title;
            text = KilnText.T("serverpage.windows.offers", ("server", server ?? KilnText.T("serverpage.unnamed")));
        }
        else
        {
            heading = KilnText.T("serverpage.windows.title");
            text = KilnText.T(state.Value.Blocked ?? "server_windows.none_offered");
        }
        var caption = KilnText.T("serverpage.windows.caption");
        var listed = state is not null && windows.Count > 1;  // more than one window: the player picks which one the button opens
        var openTop = d.FootBottom(r) - d.U(49);
        var room = openTop - d.U(15);  // what stands over the Open button ends here
        // the tallest of the offered windows' headings: choosing another never moves the switches or the list
        float HeadingHeight(string words) => d.Kit.ParagraphHeight(words, GameTextStyle.UiWindowTitle, 43, width, 2, 1.1f);
        var tallest = HeadingHeight(heading);
        if (listed) foreach (var w in windows) tallest = Math.Max(tallest, HeadingHeight(w.Title));
        var divider = d.U(16 + 10) + d.Line(GameTextStyle.UiCaption, 16);  // Divider's height
        var switches = state is { } now ? (now.HereKnown ? 2 : 1) * d.U(SwitchH) : 0;
        // under the text: the gap to the "Permissions" line, less where the switches follow it at once
        float TextGap(Keep step) => d.U(step.Permissions || state is null ? 12 + SystemDraw.InfoSectionGap : 12);
        bool Fits(Keep step, int lines, int rows) =>
            d.InfoBodyTop(r, caption, "", step.Motif) + (step.Heading ? tallest : 0) +
            (lines > 0 ? d.Kit.ParagraphHeight(text, GameTextStyle.UiBody, step.TextSize, width, lines, 1.36f) + TextGap(step) : 0) +
            (step.Permissions && state is not null ? divider : 0) + switches + (listed ? d.U(6) + divider + rows * d.U(RowH) : 0) <= room;
        var squeeze = chosen.Key is not null ? SqueezeChosen : SqueezeNone;
        var keep = squeeze[^1];
        foreach (var step in squeeze)
            if (Fits(step, step.Lines, step.Motif ? Math.Min(windows.Count, ListRows) : 1))
            {
                keep = step;
                break;
            }
        var textLines = squeeze[0].Lines;
        while (textLines > keep.Lines && !Fits(keep, textLines, 1)) textLines--;

        var y = d.InfoTop(r, "icons.genericIcons.dedicatedServer", caption, keep.Heading ? heading : "", keep.Motif);
        if (textLines > 0)
            y += d.Paragraph(x0, y, width, text, GameTextStyle.UiBody, keep.TextSize, UiToken.Sub, maxLines: textLines, lineGap: 1.36f) + TextGap(keep);
        if (keep.Heading) y += tallest - HeadingHeight(heading);
        if (state is not null && keep.Permissions) y = d.Divider(x0, x1, y, KilnText.T("serverpage.windows.permissions"));

        // Dear ImGui can score a rail item nearer than the list's first row, or the button under its last (the list is a region
        // of its own): the list's edges are linked explicitly, as on the Tools page. It moves between the rows itself.
        string? toRow = null;
        bool toSwitch = false, toOpen = false;
        if (listed && !_dialog && !d.Ctx.ModalUp)
        {
            var down = ui.KeyPressed(UiKey.Down, repeat: true) || ui.KeyPressed(UiKey.GamepadDpadDown, repeat: true);
            var up = ui.KeyPressed(UiKey.Up, repeat: true) || ui.KeyPressed(UiKey.GamepadDpadUp, repeat: true);
            if (_focusChoice) toRow = _choice;  // a dialog over the page keeps the focus: taken once it closes
            else if (down && _onSwitch) toRow = windows[0].Key;
            else if (up && _onOpen) toRow = windows[^1].Key;
            else if (up && focusedRow == windows[0].Key) toSwitch = true;
            else if (down && focusedRow == windows[^1].Key) toOpen = true;
            _focusChoice = false;
        }
        _onSwitch = _onOpen = false;

        // Where the focus leaves is drawn before where it goes: else Dear ImGui goes back to the focused item's region when it
        // comes to that item, and the request is lost.
        var listY = y + switches;
        if (toSwitch) Offered(d, x0, x1, listY, room, windows, null);
        if (toRow is not null) OpenButton();
        if (state is { } s)
        {
            var all = s.AllOn;
            y = Switch(d, x0, x1, y, "##kiln.server.all", KilnText.T("server_windows.switch_all"), KilnText.T("serverpage.windows.all_worlds"),
                ref all, out var allChanged, focusNow: toSwitch && !s.HereKnown);
            _onSwitch = !s.HereKnown && ui.LastWidget.Focused;
            if (allChanged) ServerSection.SetAll?.Invoke(all);
            if (s.HereKnown)
            {
                var here = s.HereOn;
                Switch(d, x0, x1, y, "##kiln.server.here", KilnText.T("server_windows.switch_here"), server ?? KilnText.T("serverpage.unnamed"),
                    ref here, out var hereChanged, disabled: !s.AllOn, focusNow: toSwitch);
                _onSwitch = ui.LastWidget.Focused;
                if (hereChanged) ServerSection.SetHere?.Invoke(here);
            }
        }
        if (listed && !toSwitch) Offered(d, x0, x1, listY, room, windows, toRow);
        if (toRow is null) OpenButton();

        // the main action: open the chosen window in the dialog
        void OpenButton()
        {
            var can = state is { Blocked: null } && chosen.Key is not null;
            d.At(x0, openTop);
            // the server's title in a widget's label: its "##" would cut the label there (TextFit.NoId)
            var words = chosen.Key is not null ? TextFit.NoId(KilnText.T("serverpage.windows.open_named", ("window", chosen.Title))) : KilnText.T("serverpage.windows.open");
            // a long title (or a large text scale) is cut on the button before the button leaves the panel
            var cut = d.Kit.ButtonSize(words).Width > width;
            if (cut) words = d.Fit(words, GameTextStyle.UiButton, 0, width - d.U(2 * UiKit.ButtonPadUnits));
            var label = words + "###kiln.server.open";  // "###": the same button (and focus) whatever window it names
            if (toOpen) ui.FocusKeyboardHere();
            var pressed = ui.ActionButton(label, UiButtonKind.Primary, new UiWidgetOptions { Disabled = !can, Width = cut ? width / d.S : 0 });
            _onOpen = ui.LastWidget.Focused;
            if (pressed && can && chosen.Key is { } key) OpenDialog(ui, key);
        }
    }

    // The offered windows: the "Offered" line at `top` and the rows from under it to over the Open button, in a region of their own that scrolls (the
    // inspector body of UiKit: its rail shows when there is more than fits; the wheel, the keyboard and the controller scroll
    // it through Dear ImGui, which keeps the focused row in view). The region is a little larger than the rows, for the focus
    // outline around them. `focusRow` takes the focus this frame.
    private void Offered(SystemDraw d, float x0, float x1, float top, float bottom, IReadOnlyList<(string Key, string Title)> windows,
        string? focusRow)
    {
        var ui = d.Ui;
        top = d.Divider(x0, x1, top + d.U(6), KilnText.T("serverpage.windows.offered"));
        float edge = d.U(RingRoom), h = d.U(RowH);
        var body = d.Kit.BeginBody("##kiln.server.offered", x0 - edge, x1, top - edge, bottom + edge);
        var y = body.Top + edge;
        try
        {
            var view = ui.Cursor;
            float view0 = view.WindowY, view1 = view.WindowY + view.WindowHeight;
            foreach (var (key, title) in windows)
            {
                var mine = key == _choice;
                // every row is an item (navigation reaches those out of view); only the rows in view are drawn
                WindowRow(d, x0, x1, y, key, title, y + h > view0 && y < view1, key == focusRow);
                // brought into view once: then the scroll position is the player's
                if (mine && _reveal)
                {
                    if (y < view0 || y + h > view1) ui.ScrollHere(0.5f);
                    _reveal = false;
                }
                y += h;
            }
        }
        finally
        {
            d.Kit.EndBody(y + edge - 1);  // EndBody's own last item is a pixel high
        }
    }

    // The sizes of the two switch rows, one for both: the name's, the word's after the switch (On / Off; 0: none) and the
    // width the switch takes with it. A narrow inspector (a large Kiln size, a long translation) takes a smaller name first,
    // then a smaller word; where the name is still not whole the word goes: the switch shows its state by itself, but only
    // the name says what it switches ("Desactivado" left "Ventanas del servidor" no room at all).
    private static (float Name, float Word, float Control) SwitchFit(SystemDraw d, float width)
    {
        var full = d.T.TypeOf(GameTextStyle.UiControl).Size;
        float Names(float size) => Math.Max(d.Measure(KilnText.T("server_windows.switch_all"), GameTextStyle.UiBody, size).W,
            d.Measure(KilnText.T("server_windows.switch_here"), GameTextStyle.UiBody, size).W);
        // as wide as the longer word in the player's language: turning the switch moves nothing
        float Control(float size) => Math.Max(d.U(84), d.U(SwitchTrack) + 1 + Math.Max(d.Measure(KilnText.T("widgets.on"), GameTextStyle.UiControl, size).W,
            d.Measure(KilnText.T("widgets.off"), GameTextStyle.UiControl, size).W));
        float Size(float room, float least)
        {
            float size = 24;
            while (size > least && Names(size) > room) size--;
            return size;
        }
        for (var word = full; ; word = Math.Max(SwitchWordLeast, word - 2))
        {
            var control = Control(word);
            var room = width - control - d.U(SwitchEdge);
            var name = Size(room, 18);
            if (Names(name) <= room) return (name, word, control);
            if (word <= SwitchWordLeast) break;
        }
        var bare = d.U(SwitchTrack);
        return (Size(width - bare - d.U(SwitchEdge), 14), 0, bare);
    }

    // style.css .settingrow: the name and its second line on the left, the switch on the right
    private static float Switch(SystemDraw d, float x0, float x1, float y, string id, string name, string sub, ref bool value, out bool changed,
        bool disabled = false, bool focusNow = false)
    {
        var h = d.U(SwitchH);
        var cy = y + h / 2;
        var (_, nh) = d.Measure("Ag", GameTextStyle.UiBody, 24);
        var (_, sh) = d.Measure("Ag", GameTextStyle.UiSecondary, 18);
        var (nameSize, wordSize, control) = SwitchFit(d, x1 - x0);
        var room = x1 - x0 - control - d.U(SwitchEdge);
        var ty = cy - (nh + d.U(4) + sh) / 2;
        d.Text(x0, ty + (nh - d.Measure("Ag", GameTextStyle.UiBody, nameSize).H) / 2, d.Fit(name, GameTextStyle.UiBody, nameSize, room), GameTextStyle.UiBody, nameSize,
            disabled ? UiToken.Muted : UiToken.Ink);
        d.Text(x0, ty + nh + d.U(4), d.Fit(sub, GameTextStyle.UiSecondary, 18, room), GameTextStyle.UiSecondary, 18, UiToken.Sub);
        d.Ui.PlaceNextWidget(x1 - d.U(8) - control, cy - d.U(20), x1 - d.U(8), cy + d.U(20));
        if (focusNow) d.Ui.FocusKeyboardHere();
        using (d.Ui.TokenOverride(UiKit.Sized(d.T, GameTextStyle.UiControl, wordSize > 0 ? wordSize : SwitchWordLeast)))
            changed = d.Ui.Toggle(id, ref value, new UiWidgetOptions { Disabled = disabled, NoWord = wordSize <= 0 });
        d.Rule(x0, x1, y + h - d.U(1), UiToken.Rule, 0.5f);
        return y + h;
    }

    private void WindowRow(SystemDraw d, float x0, float x1, float y, string key, string title, bool drawn, bool focusNow)
    {
        var h = d.U(RowH);
        var (clicked, item) = d.Hit("##kiln.server.w." + key, x0, y, x1, y + h, focusNow);
        var chosen = key == _choice;
        if (drawn)
        {
            if (chosen) d.Rect(x0, y, x1, y + h, d.C(UiToken.Selected));
            else if (item.Hovered) d.Rect(x0, y, x1, y + h, d.C(UiToken.Hover));
            if (chosen) d.Rect(x0, y, x0 + d.U(3), y + h, d.C(UiToken.SelectedBar));
        }
        if (item.Focused)
        {
            d.Focus(x0, y, x1, y + h);
            _focusedRow = key;
        }
        if (drawn)
        {
            var (_, th) = d.Measure("Ag", GameTextStyle.UiControl, 22);
            float tx = x0 + d.U(14), ty = y + (h - th) / 2;
            var shown = d.Fit(title, GameTextStyle.UiControl, 22, x1 - x0 - d.U(28));
            d.Text(tx, ty, shown, GameTextStyle.UiControl, 22, chosen ? UiToken.Ink : UiToken.Sub);
            // a title cut short shows whole while the pointer is on its row or it has the focus (as on the Keys page)
            if (shown != title && (item.Hovered || (item.Focused && d.Ctx.NavVisible))) d.Tip(tx, ty, title, x1);
        }
        // a click, A or Enter chooses the window and opens it. The focus alone does not choose: the way down to the Open button
        // leads over the rows below, and the button must still open the window chosen before
        if (clicked)
        {
            _choice = key;
            OpenDialog(d.Ui, key);
        }
    }

    private static UiImage? _mark;
    private static bool _markTried;

    // Kiln's launcher mark (Kiln's own art, the shell's header uses it too) at (x, y); false when it cannot load.
    private static bool KilnMark(UiDraw ui, float x, float y, float size)
    {
        if (!_markTried)
        {
            _markTried = true;
            try
            {
                using var st = typeof(PageServer).Assembly.GetManifestResourceStream("Kiln.shell.kiln-mark.png");
                if (st is not null)
                {
                    using var ms = new MemoryStream();
                    st.CopyTo(ms);
                    _mark = Ui.LoadImage(ms.ToArray());
                }
            }
            catch (Exception e) { UiEngine.Log(LogLevel.Debug, "the server dialog's Kiln mark did not load: " + e.Message); }
        }
        return _mark is { } m && ui.NineSliceImage(m, x, y, x + size, y + size, new UiNineSliceOptions { Stretch = true });
    }

    // ---- the dialog (plate 14): the server's window over the shell ----

    private void OpenMenus()
    {
        if (_dialog) CloseDialog(_d.Ui);
        ShroudlinkMenu.Open = true;
        _menus = true;
        _dialog = true;
        _dialogAppearing = true;
        EndGrip();
        _heldBefore = true;  // a drag starts with a press while the dialog shows (not the one that opened it)
        UiGameLook.PlaySound(UiSound.Open);
    }

    private void OpenDialog(UiDraw ui, string key)
    {
        _menus = false;
        _hasFoot = false;
        _dialogRows = 0;
        ServerSection.Pick?.Invoke(ui, key);
        _dialog = true;
        _dialogAppearing = true;
        EndGrip();
        _heldBefore = true;  // a drag starts with a press while the dialog shows (not the one that opened it)
        UiGameLook.PlaySound(UiSound.Open);
    }

    private void CloseDialog(UiDraw ui)
    {
        if (!_dialog) return;
        _dialog = false;
        EndGrip();  // closed while a grip was held: the size it gave is kept, and the drag ends with the window
        if (_menus) ShroudlinkMenu.Open = false;
        else ServerSection.Pick?.Invoke(ui, null);
        _menus = false;
        UiGameLook.PlaySound(UiSound.Close);
    }

    private void DrawDialog(SystemDraw d, ServerWindowsState? state)
    {
        var ui = d.Ui;
        if (!_menus && (ServerSection.DrawPicked is null || state is null))
        {
            CloseDialog(ui);
            return;
        }
        float w = ui.Width, h = ui.Height;
        ui.NextWindowPos(0, 0, 1);
        ui.NextWindowSize(w, h, 1);
        if (_dialogAppearing) ui.FocusNextWindow();
        var appearing = _dialogAppearing;
        _dialogAppearing = false;
        bool began;
        using (ui.PushVar(UiStyleVar.WindowPadding, 0, 0))
        using (ui.PushVar(UiStyleVar.WindowBorderSize, 0))
            began = ui.BeginWindowNoClose("###kiln.shell.serverwindow", ModManagerChrome.PageFlags(true));
        var keep = true;
        try
        {
            if (began) keep = DialogBody(d, state ?? default, w, h, appearing);
        }
        finally
        {
            ui.EndWindow();
        }
        if (!keep) CloseDialog(ui);
    }

    private bool DialogBody(SystemDraw d, ServerWindowsState state, float w, float h, bool appearing)
    {
        var ui = d.Ui;
        d.Rect(0, 0, w, h, d.C(UiToken.Scrim));
        // plate 14: 635 units wide, as tall as the window's rows (last frame's), at most the screen less 80 units across and
        // 160 down; its rows scroll inside it beyond that. The player resizes it by its grips (kiln#185): then the size they
        // gave this window, kept inside the screen the same way
        var rows = (_dialogRows > 0 ? _dialogRows : d.U(160)) + 2;  // 2 px over the rows: ImGui truncates a child's size
        var foot = _hasFoot ? d.U(FootGap + 1 + FootPad + ButtonH) : 0;
        var titleH = _titleH > 0 ? _titleH : d.U(TitleSize * 1.1f);
        var key = _menus ? "#shroudlink-menus" : state.Picked ?? "";
        if (!_sizes.TryGetValue(key, out var player)) _sizes[key] = player = ServerDialogSize.Remembered(key);
        // everything but the rows; a size the player gives keeps the rows' region at its least (60 units, below) over the foot
        var parts = d.U(PadTop + HeadH + TitleTop) + titleH + d.U(TitleUnder) + foot + d.U(PadBottom);
        var least = parts + d.U(60) + 2;
        var (pw, ph) = ServerDialogSize.Fit(player, d.U(DialogW), parts + rows, w, h, d.U(1), least);
        float x0 = MathF.Round((w - pw) / 2), y0 = MathF.Round((h - ph) / 2), x1 = x0 + pw, y1 = y0 + ph;
        ui.PlaceNextWidget(x0, y0, x1, y1);
        if (!ui.BeginGamePanel("##kiln.server.dialog", UiPanelStyle.Framed)) return true;
        var keep = true;
        try
        {
            float ix0 = x0 + d.U(PadSide), ix1 = x1 - d.U(PadSide);
            // the head row (style.css .winhead): Kiln's mark and the kicker, the close square on the right
            float hy0 = y0 + d.U(PadTop), hy1 = hy0 + d.U(HeadH), hcy = (hy0 + hy1) / 2;
            var title = _menus ? KilnText.T("serverpage.menus.caption") : (state.Windows ?? []).FirstOrDefault(x => x.Key == state.Picked).Title ?? "";
            var server = _view.Kind == ServerKind.None ? "" : _view.Title;
            var kicker = string.IsNullOrEmpty(server) ? KilnText.T("serverpage.dialog.kicker_plain")
                : KilnText.T("serverpage.dialog.kicker", ("server", server));
            if (!KilnMark(ui, ix0, hcy - d.U(13), d.U(26))) d.Diamond(ix0 + d.U(13), hcy, d.U(9), d.C(UiToken.Ember));
            var cap = d.Fit(kicker.ToUpper(System.Globalization.CultureInfo.CurrentCulture), GameTextStyle.UiCaption, 14, ix1 - ix0 - d.U(37 + 54));
            var (_, kh) = d.Measure(cap, GameTextStyle.UiCaption, 14);
            d.Text(ix0 + d.U(37), hcy - kh / 2, cap, GameTextStyle.UiCaption, 14, UiToken.CaptionGold);
            // the close button (style.css .close: a 34-unit square with its ×)
            var (closed, ci) = d.Hit("##kiln.server.dialog.close", ix1 - d.U(HeadH), hy0, ix1, hy1);
            d.Rect(ix1 - d.U(HeadH), hy0, ix1, hy1, d.C(ci.Hovered ? UiToken.HoverControl : UiToken.Field));
            d.Rect(ix1 - d.U(HeadH), hy0, ix1, hy1, d.C(UiToken.FieldEdge), d.U(1));
            if (ci.Focused) d.Focus(ix1 - d.U(HeadH), hy0, ix1, hy1);
            var (_, xh) = d.Measure("×", GameTextStyle.UiControl, 24);
            d.Text(ix1 - d.U(HeadH / 2), hcy - xh / 2, "×", GameTextStyle.UiControl, 24, UiToken.Ink, TextAlign.Center);
            if (closed) keep = false;
            // the title (style.css .dialog h2: 38 units on a 1.1 line, 22 under the head, 12 over the rows)
            var y = hy1 + d.U(TitleTop);
            var step = d.U(TitleSize * 1.1f);
            var lines = Math.Min(2, d.Wrap(title, GameTextStyle.UiWindowTitle, TitleSize, ix1 - ix0).Length);
            var tgh = d.Line(GameTextStyle.UiWindowTitle, TitleSize);
            d.Paragraph(ix0, y + (step - tgh) / 2, ix1 - ix0, title, GameTextStyle.UiWindowTitle, TitleSize, maxLines: 2, lineGap: 1.1f);
            _titleH = Math.Max(1, lines) * step;
            y += _titleH + d.U(TitleUnder);
            // Kiln.Blocks' rows (the notice, fields, links; the server's buttons go to the foot) in the game's look (ServerDialogLook);
            // the region ends inside the panel's padding (else the panel scrolls)
            d.At(ix0, y);
            var bottom = y1 - d.U(PadBottom) - foot;
            var open = ui.BeginChild("##kiln.server.dialog.rows", ix1 - ix0, Math.Max(d.U(60), bottom - y), UiChildFlags.NavFlattened,
                UiWindowFlags.NoBackground);
            try
            {
                if (open)
                {
                    if (appearing) ui.DefaultFocus();
                    var top = ui.Cursor.Y;
                    using (ui.TokenLook())
                    {
                        if (_menus)
                        {
                            ShroudlinkMenu.Draw(ui);
                            if (!ShroudlinkMenu.Open) keep = false;
                        }
                        else if (ServerSection.DrawPicked?.Invoke(ui) != true) keep = false;
                    }
                    // the last row's item spacing is no part of the rows (the foot's 24 units start at the last row)
                    _dialogRows = Math.Max(d.U(40), ui.Cursor.Y - top - d.U(ServerDialogLook.ItemGap));
                }
            }
            finally
            {
                ui.EndChild();
            }
            // the foot (plate 14): a rule and the server's own buttons, right-aligned, the main one in gold
            if (!_menus && keep && ServerSection.DrawPickedFoot is { } drawFoot)
            {
                var by1 = y1 - d.U(PadBottom);
                if (_hasFoot) d.Rule(ix0, ix1, by1 - d.U(ButtonH + FootPad + 1), UiToken.Rule, 0.8f);
                _hasFoot = drawFoot(ui, ix1, by1 - d.U(ButtonH) / 2, appearing);
            }
            else _hasFoot = false;
        }
        finally
        {
            ui.EndGamePanel();
        }
        if (keep) Grips(d, key, x0, y0, x1, y1, w, h, least);
        return keep;
    }

    // The dialog's resize grips (kiln#185): its right edge, its bottom edge and its bottom right corner, half outside the
    // panel (this full-screen window has the pointer there) and half over its padding (no widget of the panel's there). A
    // press on one starts a drag that sets this window's size (the dialog stays centred) once the pointer moves; the release
    // (or the dialog closing) remembers it. The pointer and the left button are read, no widget is made: navigation never
    // lands on a grip. Mouse only. Called right after the panel ends (its child window is the item drawn last).
    private void Grips(SystemDraw d, string key, float x0, float y0, float x1, float y1, float w, float h, float leastH)
    {
        var ui = d.Ui;
        var g = d.U(ServerDialogSize.Grip);
        // ImGui's hover says the pointer is on the dialog itself: on its panel (the item drawn last) or on this full-screen
        // window's scrim (an empty item over the dialog and its grips); not on a pop-up (a drop-down's list running past the
        // panel), the link question, the shell's confirmation or another window over it, nor while a pop-up is open (that
        // press only closes it) or a widget holds the mouse. A press anywhere else is never a grip's.
        var onPanel = ui.ItemHovered;
        d.At(x0, y0);
        ui.Space(MathF.Max(1, MathF.Min(w, x1 + g) - x0), MathF.Max(1, MathF.Min(h, y1 + g) - y0));
        var onDialog = onPanel || ui.ItemHovered;
        var held = ui.ButtonHeld();
        var p = ui.Pointer;
        var over = onDialog && p is { } q ? ServerDialogSize.EdgeAt(q.X, q.Y, x0, y0, x1, y1, g) : ServerDialogSize.Edge.None;
        if (held && !_heldBefore && over != ServerDialogSize.Edge.None && p is { } at)
        {
            _grip = over;
            _gripKey = key;
            _gripMoved = false;
            _gripFrom = (at.X, at.Y, x1 - x0, y1 - y0);
        }
        else if (_grip != ServerDialogSize.Edge.None && (!held || _gripKey != key)) EndGrip();
        _heldBefore = held;
        if (_grip != ServerDialogSize.Edge.None && p is { } now)
        {
            float dx = now.X - _gripFrom.X, dy = now.Y - _gripFrom.Y;
            // a click on a grip (no move) keeps the size it had: a window that follows its rows' height still does
            _gripMoved |= ServerDialogSize.Moved(dx, dy);
            if (_gripMoved) _sizes[key] = ServerDialogSize.Drag(_gripFrom.W, _gripFrom.H, _grip, dx, dy, w, h, d.U(1), leastH);
        }
        // the corner's mark: six dots in a step over the padding, gold while a grip is under the pointer or held
        var c = d.C(_grip != ServerDialogSize.Edge.None || over != ServerDialogSize.Edge.None ? UiToken.CaptionGold : UiToken.Rule);
        float dot = MathF.Max(2, d.U(3)), step = d.U(5);
        for (var i = 0; i < 3; i++)
            for (var j = 0; j <= i; j++)
            {
                float cx = x1 - d.U(9) - j * step, cy = y1 - d.U(9) - (i - j) * step;
                d.Rect(cx - dot / 2, cy - dot / 2, cx + dot / 2, cy + dot / 2, c);
            }
    }

    // Ends a grip's drag (the release, the dialog closing or another opening): the size it gave, when the pointer moved,
    // remembered for the window it resized.
    private void EndGrip()
    {
        if (_grip != ServerDialogSize.Edge.None && _gripMoved && _gripKey is { } k && _sizes.GetValueOrDefault(k) is { } given)
            ServerDialogSize.Remember(k, given);
        _grip = ServerDialogSize.Edge.None;
        _gripKey = null;
        _gripMoved = false;
    }
}

/// <summary>When Esc / B closes the Server page's dialog (its own Back while it holds the shell's keys).</summary>
internal static class ServerDialogKeys
{
    /// <summary>Escape or B went down and the press is the dialog's: not a field's (one has the keyboard now, or had it last
    /// frame: that press left it), not a game-look widget's of the dialog (a drop-down it closed), not the shell's
    /// confirmation's (it is up) and not a link's question's (Client.OpenUrl's window answers it Cancel).</summary>
    public static bool Closes(bool escape, bool padB, bool typing, bool typedBefore, bool widgetHeld, bool modalUp, bool linkAsked,
        bool mouseBack = false) =>
        (escape || padB || mouseBack) && !typing && !typedBefore && !widgetHeld && !modalUp && !linkAsked;
}

/// <summary>A server window's rows in the Server page's dialog as plate 14 draws them (style.css .dialog p, .fieldlabel,
/// .dialog .actions): Kiln.Blocks' ServerUiView draws the window's notice, field labels and buttons with these, and the
/// preview's plate 14 draws its fixture with them, so the gate measures Kiln's own drawing. Render thread, inside the
/// dialog's rows (under its token look) or its foot.</summary>
internal static class ServerDialogLook
{
    /// <summary>The rows' item spacing in units (the token look's ImGui ItemSpacing.y: the spacing scale's 8).</summary>
    internal const float ItemGap = 8;

    private const float NoticeSize = 23, NoticeLine = 1.36f, NoticeUnder = 12, LabelSize = 19, LabelUnder = 7, FieldSize = 19;
    private const float ButtonGap = 12, ButtonPad = 19, ButtonMin = 170;

    private static float S => UiGameLook.Scale.Scale is > 0 and var s ? s : 1;

    private static (string Text, float Width, uint Revision, string[] Lines) _wrapped = ("", -1, 0, []);
    private static UiTokenOverride? _field;
    private static uint _fieldRevision = uint.MaxValue;

    /// <summary>A window's notice: 23 units in the secondary ink on 1.36 lines, wrapped to the rows' width, 12 units over
    /// what follows. Without kiln.ui.theme: ImGui's wrapped text.</summary>
    public static void Notice(UiDraw ui, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var c = ui.Cursor;
        var width = c.AvailWidth;
        var (_, measured) = ui.MeasureStyledText("Ag", GameTextStyle.UiBody, NoticeSize);
        var h = NoticeSize * SystemDraw.LineEm * S;  // the face's line (SystemDraw.Line)
        if (measured <= 0 || width <= 0)
        {
            ui.TextWrapped(text);
            return;
        }
        var t = UiGameLook.Tokens;
        if (_wrapped.Text != text || _wrapped.Width != width || _wrapped.Revision != t.Revision)
            _wrapped = (text, width, t.Revision, TextFit.Wrap(text, width, x => ui.MeasureStyledText(x, GameTextStyle.UiBody, NoticeSize).Width));
        var lines = _wrapped.Lines;
        var step = NoticeSize * NoticeLine * S;
        using (ui.TokenOverride(SystemDraw.InkOf(t, GameTextStyle.UiBody, UiToken.Sub)))
            for (var i = 0; i < lines.Length; i++)
                ui.StyledText(c.ScreenX, c.ScreenY + i * step + (step - h) / 2, lines[i], GameTextStyle.UiBody, NoticeSize);
        // the block as one item: its lines and the margin under it, less the spacing ImGui adds after an item
        ui.Selectable("##kiln.sui.notice", false, width, Math.Max(1, lines.Length * step + (NoticeUnder - ItemGap) * S), UiSelectableFlags.Disabled);
    }

    /// <summary>A field's label over it: 19 units in the secondary ink, wrapped to the rows' width (kiln#185: a label is up
    /// to 128 characters), 7 units over the field. Without kiln.ui.theme: ImGui's wrapped text.</summary>
    public static void FieldLabel(UiDraw ui, string text)
    {
        var c = ui.Cursor;
        var (lw, lh) = ui.MeasureStyledText(text, GameTextStyle.UiSecondary, LabelSize);
        if (lh <= 0)
        {
            ui.TextWrapped(text);
            return;
        }
        var h = LabelSize * SystemDraw.LineEm * S;  // the face's line (SystemDraw.Line)
        var t = UiGameLook.Tokens;
        var n = 1;
        using (ui.TokenOverride(SystemDraw.InkOf(t, GameTextStyle.UiSecondary, UiToken.Sub)))
        {
            // a label that fits (most do) is one line as before; a longer one is wrapped once and kept (not every frame)
            if (lw <= c.AvailWidth || c.AvailWidth <= 0) ui.StyledText(c.ScreenX, c.ScreenY, text, GameTextStyle.UiSecondary, LabelSize);
            else
            {
                var lines = LabelLines(ui, text, c.AvailWidth, t.Revision);
                for (var i = 0; i < lines.Length; i++)
                    ui.StyledText(c.ScreenX, c.ScreenY + i * h, lines[i], GameTextStyle.UiSecondary, LabelSize);
                n = lines.Length;
            }
        }
        ui.SetCursor(c.X, c.Y + n * h + LabelUnder * S);
    }

    // wrapped labels by their text, at the width and tokens they were wrapped for (a window has a few fields; a page that
    // changes its labels all the time starts the cache over at 64)
    private static readonly Dictionary<string, (float Width, uint Revision, string[] Lines)> Labels = new(StringComparer.Ordinal);

    private static string[] LabelLines(UiDraw ui, string text, float width, uint revision)
    {
        if (Labels.TryGetValue(text, out var k) && k.Width == width && k.Revision == revision) return k.Lines;
        if (Labels.Count >= 64) Labels.Clear();
        var lines = TextFit.Wrap(text, width, x => ui.MeasureStyledText(x, GameTextStyle.UiSecondary, LabelSize).Width);
        Labels[text] = (width, revision, lines);
        return lines;
    }

    /// <summary>The scope a dialog's text field draws in: its text at the label's 19 units (style.css: the field takes its
    /// label's font).</summary>
    public static UiTokenScope FieldType(UiDraw ui)
    {
        var t = UiGameLook.Tokens;
        if (_field is null || _fieldRevision != t.Revision)
        {
            _fieldRevision = t.Revision;
            _field = new UiTokenOverride().SetType(GameTextStyle.UiControl, t.TypeOf(GameTextStyle.UiControl) with { Size = FieldSize });
        }
        return ui.TokenOverride(_field);
    }

    /// <summary>A label's words without its ImGui id ("Save###kiln.sui.r.save" -> "Save").</summary>
    public static string Shown(string label)
    {
        var i = label.IndexOf("##", StringComparison.Ordinal);
        return i < 0 ? label : label[..i];
    }

    /// <summary>A button in the rows: wrap inside its padding and grow vertically, with a separate stable widget id.
    /// Foot buttons need no wrapping: FootFits only puts them there when their full labels fit.</summary>
    internal static bool RowButton(UiDraw ui, string label, string id, bool gameLook, UiButtonKind kind = UiButtonKind.Secondary,
        bool disabled = false, bool defaultFocus = false, bool fit = false, bool small = false)
    {
        var c = ui.Cursor;
        var width = Math.Max(1, c.AvailWidth);
        var scale = gameLook ? S : ui.Scale;
        var tokens = UiGameLook.Tokens;
        // The token look uses Space3 + 1 horizontally; older looks use at most 10. Leave short buttons' padding alone.
        var pad = (gameLook ? ButtonPad : Math.Max(10, tokens.Metric(UiMetric.Space3) + 1)) * scale;
        var font = gameLook ? tokens.TypeOf(GameTextStyle.UiButton).Size * scale : 0;
        var sample = gameLook ? ui.MeasureStyledText("Ag", GameTextStyle.UiButton) : default;
        var styled = sample.Height > 0;
        if (!styled) sample = ui.MeasureText("Ag", font);
        var key = (id, gameLook);
        if (!Buttons.TryGetValue(key, out var b) || b.Label != label || b.Width != width || b.Scale != scale || b.Tokens != tokens
            || b.Sample != sample || b.Styled != styled)
        {
            if (Buttons.Count >= 1024) Buttons.Clear();
            b = WrapButton(ui, label, id, width, scale, pad, tokens, font, styled, sample);
            Buttons[key] = b;
        }
        if (!gameLook)
        {
            // Short buttons keep the active look's padding and natural height; only wrapped ones fix their padding.
            using var padding = b.Text.Contains('\n') ? ui.PushVar(UiStyleVar.FramePadding, pad, 6 * scale) : default;
            using var danger = kind is UiButtonKind.Destructive or UiButtonKind.DestructivePlain
                ? ui.PushColor(UiColorSlot.Button, Color.Red.WithAlpha(170)) : default;
            width = b.Text.Contains('\n') ? Math.Min(width, b.TextWidth + 2 * pad) : 0;
            var pressed = small ? ui.SmallButton(b.Widget) : ui.Button(b.Widget, width);
            if (defaultFocus) ui.DefaultFocus();
            return pressed && !disabled;
        }
        using var size = b.Height is { } height ? ui.TokenOverride(height) : default;
        return ui.ActionButton(b.Widget, kind, new UiWidgetOptions { Width = fit && b.Height is null ? 0 : -1,
            Disabled = disabled, DefaultFocus = defaultFocus });
    }

    private sealed record ButtonWrap(string Label, float Width, float Scale, UiTokens Tokens, (float Width, float Height) Sample,
        bool Styled, string Text, string Widget, float TextWidth, UiTokenOverride? Height);
    private static readonly Dictionary<(string Id, bool GameLook), ButtonWrap> Buttons = [];

    // Keep both wrapping and its measuring closure off the unchanged-frame path, as for LabelLines above.
    private static ButtonWrap WrapButton(UiDraw ui, string label, string id, float width, float scale, float pad, UiTokens tokens,
        float font, bool styled, (float Width, float Height) sample)
    {
        float Measure(string s) => styled ? ui.MeasureStyledText(s, GameTextStyle.UiButton).Width : ui.MeasureText(s, font).Width;
        var text = TextFit.NoId(label);
        var room = Math.Max(1, width - 2 * pad);
        if (Measure(text) > room)
            text = string.Join('\n', UiTooltipWrap.Wrap(text.Replace("\r", "").Split('\n'), room, Measure));
        var h = styled ? ui.MeasureStyledText(text, GameTextStyle.UiButton).Height : ui.MeasureText(text, font).Height;
        var height = font > 0 && h > sample.Height ? new UiTokenOverride().SetMetric(UiMetric.ButtonHeight,
            tokens.Metric(UiMetric.ButtonHeight) + (h - sample.Height) / scale) : null;
        return new(label, width, scale, tokens, sample, styled, text, text + id, Measure(text), height);
    }

    internal static bool AnswersFit(UiDraw ui, string first, string second, bool gameLook) => gameLook
        ? ButtonWidth(ui, first) + ButtonWidth(ui, second) + ButtonGap * S <= ui.Cursor.AvailWidth
        : ui.MeasureText(first).Width + ui.MeasureText(second).Width + (4 * 13 + 12) * ui.Scale <= ui.Cursor.AvailWidth;

    // Compact link actions share a line as before while the next one fits; otherwise it starts its own wrapped line.
    internal static void SameLineButton(UiDraw ui, string label)
    {
        var c = ui.Cursor;
        if (ui.LastItem.MaxX + (12 + 2 * 13) * ui.Scale + ui.MeasureText(label).Width <= c.ScreenX + c.AvailWidth)
            ui.SameLine();
    }

    /// <summary>A foot button's width in pixels (kiln.ui.widgets' button: its label and 19 units each side, at least 170).</summary>
    public static float ButtonWidth(UiDraw ui, string label) =>
        Math.Max(ButtonMin * S, ui.MeasureStyledText(Shown(label), GameTextStyle.UiButton).Width + 2 * ButtonPad * S);

    /// <summary>The buttons of <paramref name="widths"/> (pixels) fit on the foot's one line of <paramref name="room"/>
    /// pixels, <paramref name="gap"/> apart. None: no foot.</summary>
    public static bool FootFits(IReadOnlyList<float> widths, float gap, float room)
    {
        if (widths.Count == 0) return false;
        var sum = gap * (widths.Count - 1);
        foreach (var w in widths) sum += w;
        return sum <= room;
    }

    /// <summary>Whether the buttons labelled <paramref name="labels"/> fit on the foot's line of <paramref name="room"/> pixels.</summary>
    public static bool FootFits(UiDraw ui, IReadOnlyList<string> labels, float room)
    {
        if (labels.Count == 0) return false;
        var widths = new float[labels.Count];
        for (var i = 0; i < labels.Count; i++) widths[i] = ButtonWidth(ui, labels[i]);
        return FootFits(widths, ButtonGap * S, room);
    }

    /// <summary>The foot's buttons on the line centred at <paramref name="cy"/>, right-aligned at <paramref name="right"/>
    /// (screen pixels), 12 units apart, in their order (the last one the main action); the first takes the focus when the
    /// dialog appears (the safe choice comes first). Answers the index of the one pressed, or -1.</summary>
    public static int Foot(UiDraw ui, float right, float cy, IReadOnlyList<(string Label, UiButtonKind Kind)> buttons, bool appearing, bool disabled)
    {
        var s = S;
        float sum = ButtonGap * s * Math.Max(0, buttons.Count - 1);
        Span<float> widths = buttons.Count <= 8 ? stackalloc float[buttons.Count] : new float[buttons.Count];
        for (var i = 0; i < buttons.Count; i++) sum += widths[i] = ButtonWidth(ui, buttons[i].Label);
        var x = right - sum;
        var h = 49 * s;
        var pressed = -1;
        for (var i = 0; i < buttons.Count; i++)
        {
            if (i == 0 && appearing) ui.FocusKeyboardHere();  // the next control: the first button
            ui.PlaceNextWidget(x, cy - h / 2, x + widths[i], cy + h / 2);
            if (ui.ActionButton(buttons[i].Label, buttons[i].Kind, new UiWidgetOptions { Disabled = disabled, DefaultFocus = i == 0 })) pressed = i;
            x += widths[i] + ButtonGap * s;
        }
        return pressed;
    }
}
