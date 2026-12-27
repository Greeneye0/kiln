// SPDX-License-Identifier: MIT
// The Kiln menu's Server section (docs/kiln/ui.md "The Kiln menu"; docs/kiln/services/server-ui.md "On the player's game"):
// the player's switches, the windows the server this game is on offers, and the page of the one the player picked. Render
// thread. A window opens only when the player picks it here (a server cannot pop one up). A Secret field is a masked field
// over a pinned buffer of this view (never a string), cleared after a submit, when the window closes or another is picked,
// when its row goes away, and when the section was not drawn for a frame. A page with a Secret field always shows Kiln's own
// warning line. A link opens only through Client.OpenUrl (the player confirms the host); a Sensitive link shows its host and
// "…" until the player presses Show. Every line of text wraps at the width of the rows (Say; kiln#185).
using System.Security.Cryptography;
using System.Text;

#pragma warning disable KILNX033 // the Kiln shell's dialog draws the rows with kiln.ui.widgets (the redesign, 0.2.0-dev.32.2)

namespace Kiln;

internal static class ServerUiView
{
    private static string? _selected;
    private static ulong _lastFrame;
    private static bool _typing;
    private static ulong _typingFrame;

    private sealed class Draft
    {
        public string? ServerValue;
        public string Text = "";
        public bool On;
        public int Choice;
    }

    private static readonly Dictionary<string, Draft> Drafts = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, byte[]> Secrets = new(StringComparer.Ordinal);  // row id → pinned, NUL-terminated
    private static readonly HashSet<string> ShownLinks = new(StringComparer.Ordinal);
    private static string? _confirming;  // a button waiting for its Confirm
    private static bool _look;           // the Kiln shell's dialog: fields, choices, switches and buttons in the game's look
    private static bool _foot;           // ... and the server's buttons in the dialog's foot (they fit on its line)
    private static int _pageVersion = -1;
    private static ulong _pageRevision;

    /// <summary>Kiln.Ui's Server section draws through this (set once at Kiln.Blocks' start on a client).</summary>
    internal static void Install()
    {
        ServerSection.Draw = Draw;
        ServerSection.Typing = frame => _typing && frame - _typingFrame <= 1;
        // the Kiln shell's Server page (0.2.0-dev.32.2): its own switches, and the window in a dialog drawn by Page below
        ServerSection.State = State;
        ServerSection.SetAll = on => ServerUiSettings.Enabled = on;
        ServerSection.SetHere = here =>
        {
            if (ServerUiSettings.CurrentServer() is { } id) ServerUiSettings.SetOffFor(id, !here);
        };
        ServerSection.Pick = Pick;
        ServerSection.DrawPicked = DrawPicked;
        ServerSection.DrawPickedFoot = DrawPickedFoot;
    }

    // What blocks a window now (the old section's empty states), or null.
    private static string? Blocked(ServerUiClient client)
    {
        if (!ServerUiSettings.Enabled) return "server_windows.off_all";
        if (!client.ServerOffers) return "server_windows.none_server";
        if (!ServerUiSettings.AllowedHere()) return "server_windows.off_here";
        if (!UiDraw.PasswordFieldsSupported) return "server_windows.no_masked";
        return client.Windows.Count == 0 ? "server_windows.none_offered" : null;
    }

    private static ServerWindowsState State()
    {
        var client = ServerUiClient.Shared;
        var id = ServerUiSettings.CurrentServer();
        var blocked = Blocked(client);
        var windows = blocked is null ? client.Windows.Select(w => (w.Key, w.Title)).ToArray() : [];
        return new ServerWindowsState(ServerUiSettings.Enabled, id is not null, id is not null && !ServerUiSettings.OffFor(id), blocked, windows,
            blocked is null ? _selected : null);
    }

    private static void Pick(UiDraw ui, string? key)
    {
        Close();
        if (key is null || Blocked(ServerUiClient.Shared) is not null || ServerUiClient.Shared.Windows.All(w => w.Key != key)) return;
        _selected = key;
        _lastFrame = ui.FrameNumber;
        ServerUiClient.Shared.Open(key);
    }

    // The open window's page for the Server page's dialog: the old section's rules (a frame without it closes the window, the
    // switches close it, a window the server took back closes), its page drawn as there.
    private static bool DrawPicked(UiDraw ui)
    {
        if (ui.FrameNumber > _lastFrame + 1) Close();
        _lastFrame = ui.FrameNumber;
        _typing = false;
        var client = ServerUiClient.Shared;
        if (_selected is null) return false;
        if (Blocked(client) is not null || client.Windows.All(w => w.Key != _selected))
        {
            Close();
            return false;
        }
        if (client.Get(_selected) is not { } shown)
        {
            Say(ui, TextInk.Muted, KilnText.T("server_windows.opening"));
            return true;
        }
        _look = UiWidgets.Available;
        // the server's buttons go to the dialog's foot when they fit on its line (a window may send up to 200, labels up to
        // 64 characters): else they stay in the rows, full width
        _foot = _look && FootFits(ui, shown);
        Foot.Clear();
        _footShown = shown;
        try
        {
            Page(ui, client, shown, title: false);
            // a button of the foot waits for its Confirm: its question under the rows, its answers in the foot
            if (_foot && _confirming is { } c && Foot.FirstOrDefault(b => b.Id == c) is { } asked) ui.TextWrapped(asked.Confirm ?? "");
        }
        finally
        {
            _look = _foot = false;
        }
        return true;
    }

    private static bool FootFits(UiDraw ui, ServerUiClient.Shown shown)
    {
        if (shown.Closed is not null) return false;
        var labels = new List<string>();
        foreach (var r in shown.Rows)
            if (r.Type == "button") labels.Add(r.Label ?? r.Id);
        // A short server label can ask a question whose translated answers are wider than the foot.
        return ServerDialogLook.FootFits(ui, labels, ui.Cursor.AvailWidth)
            && (_confirming is null || ServerDialogLook.AnswersFit(ui,
                KilnText.T("server_windows.confirm_no"), KilnText.T("server_windows.confirm_yes"), true));
    }

    private static readonly List<ServerUiWire.Row> Foot = [];

    private static ServerUiClient.Shown? _footShown;

    // The shell's dialog foot (ServerSection.DrawPickedFoot): the server's buttons of this frame's page (ServerDialogLook.Foot:
    // right-aligned from `right` on the line centred at `cy`, screen pixels), in their order with the last one the main
    // action (gold; red when it is dangerous) and the first one focused when the dialog appears (the safe choice comes first
    // in a window's rows); a button waiting for its Confirm shows No and Yes instead. False: the page has no buttons there.
    private static bool DrawPickedFoot(UiDraw ui, float right, float cy, bool appearing)
    {
        if (Foot.Count == 0 || _footShown is not { } shown) return false;
        var client = ServerUiClient.Shared;
        var asked = _confirming is { } c ? Foot.FirstOrDefault(b => b.Id == c) : null;
        if (asked is not null)
        {
            var answer = ServerDialogLook.Foot(ui, right, cy,
            [
                (KilnText.T("server_windows.confirm_no") + "###kiln.sui.r." + asked.Id + ".no", UiButtonKind.Secondary),
                (KilnText.T("server_windows.confirm_yes") + "###kiln.sui.r." + asked.Id + ".yes", asked.Danger == true ? UiButtonKind.Destructive : UiButtonKind.Primary),
            ], appearing, disabled: false);
            if (answer >= 0) _confirming = null;
            if (answer == 1) Send(client, shown, asked);
            return true;
        }
        var buttons = new (string Label, UiButtonKind Kind)[Foot.Count];
        for (var i = 0; i < Foot.Count; i++)
        {
            var r = Foot[i];
            var main = i == Foot.Count - 1;
            buttons[i] = ((r.Label ?? r.Id) + "###kiln.sui.r." + r.Id, r.Danger == true ? main ? UiButtonKind.Destructive : UiButtonKind.DestructivePlain
                                                                                        : main ? UiButtonKind.Primary : UiButtonKind.Secondary);
        }
        var pressed = ServerDialogLook.Foot(ui, right, cy, buttons, appearing, disabled: shown.Waiting);
        if (pressed >= 0 && !shown.Waiting)
        {
            var r = Foot[pressed];
            if (r.Confirm is { Length: > 0 }) _confirming = r.Id;
            else Send(client, shown, r);
        }
        return true;
    }

    internal static void Draw(UiDraw ui)
    {
        if (ui.FrameNumber != _lastFrame + 1) Close();  // the section was not drawn for a frame (the menu closed, another section): the window closes, nothing typed or shown stays
        _lastFrame = ui.FrameNumber;
        _typing = false;
        var client = ServerUiClient.Shared;
        var on = ServerUiSettings.Enabled;
        if (ui.Checkbox(KilnText.T("server_windows.switch_all") + "###kiln.sui.all", ref on)) ServerUiSettings.Enabled = on;
        if (ServerUiSettings.CurrentServer() is { } serverId)
        {
            ui.SameLine();
            var here = !ServerUiSettings.OffFor(serverId);
            if (ui.Checkbox(KilnText.T("server_windows.switch_here") + "###kiln.sui.here", ref here)) ServerUiSettings.SetOffFor(serverId, !here);
        }
        ui.Separator();
        if (!ServerUiSettings.Enabled) { Close(); ui.TextWrapped(KilnText.T("server_windows.off_all")); return; }
        if (!client.ServerOffers) { Close(); ui.TextWrapped(KilnText.T("server_windows.none_server")); return; }
        if (!ServerUiSettings.AllowedHere()) { Close(); ui.TextWrapped(KilnText.T("server_windows.off_here")); return; }
        if (!UiDraw.PasswordFieldsSupported) { Close(); ui.TextWrapped(KilnText.T("server_windows.no_masked")); return; }
        var windows = client.Windows;
        if (windows.Count == 0) { Close(); ui.TextWrapped(KilnText.T("server_windows.none_offered")); return; }
        if (_selected is not null && windows.All(w => w.Key != _selected)) Close();
        foreach (var w in windows)
        {
            if (ui.Selectable(w.Title + "###kiln.sui.w." + w.Key, w.Key == _selected) && w.Key != _selected)
            {
                Close();
                _selected = w.Key;
                client.Open(w.Key);
            }
        }
        ui.Separator();
        if (_selected is null) { Say(ui, TextInk.Muted, KilnText.T("server_windows.pick")); return; }
        if (client.Get(_selected) is not { } shown) { Say(ui, TextInk.Muted, KilnText.T("server_windows.opening")); return; }
        Page(ui, client, shown);
    }

    /// <summary>How long a window waits for its server before it says so.</summary>
    internal const long NoAnswerMs = 2_000;

    /// <summary>What the window waits for, as its text's key (null: nothing): its first page or a button's answer, and why
    /// neither can come while the hosted world is <paramref name="paused"/>.</summary>
    internal static string? WaitKey(ServerUiClient.Shown shown, bool paused, long now)
    {
        if (shown.Closed is not null) return null;
        var opening = shown.Revision == 0;
        if (!opening && !shown.Waiting) return null;
        if (paused) return opening ? "server_windows.paused" : "server_windows.paused_sent";
        if (now - (opening ? shown.AskedAt : shown.PressedAt) >= NoAnswerMs) return "server_windows.no_answer";
        return opening ? "server_windows.opening" : "server_windows.sending";
    }

    private static void SayWait(UiDraw ui, string key) =>
        Say(ui, key is "server_windows.opening" or "server_windows.sending" ? TextInk.Muted : TextInk.Orange, KilnText.T(key, ("key", MenuKeyText())));

    // The Kiln menu's key as the player's keyboard names it.
    private static string MenuKeyText()
    {
        try { return KeyLayout.Show(KeyBindings.MenuKey); }
        catch (Exception) { return KeyLayout.Show(KeyBindings.MenuDefault); }
    }

    private static void Page(UiDraw ui, ServerUiClient client, ServerUiClient.Shown shown, bool title = true)
    {
        if (title) Say(ui, TextInk.Plain, shown.Title);  // the shell's dialog has the title in its own head
        if (shown.Closed is { } why)
        {
            ui.TextWrapped(why);
            if (ServerDialogLook.RowButton(ui, KilnText.T("server_windows.open_again"), "###kiln.sui.again", false))
            {
                var key = shown.Key;
                Close();
                _selected = key;
                client.Open(key);
            }
            return;
        }
        var wait = WaitKey(shown, ServerUiChannel.WorldPaused, client.Clock());
        if (shown.Revision == 0)
        {
            if (wait is not null) SayWait(ui, wait);  // no page yet: without this line the window was empty
            return;
        }
        if (shown.Version != _pageVersion)
        {
            if (shown.Revision != _pageRevision) Reconcile(shown);
            _pageVersion = shown.Version;
            _pageRevision = shown.Revision;
        }
        if (shown.Notice is { } notice)
        {
            if (_look) ServerDialogLook.Notice(ui, notice);  // plate 14: the notice in the dialog's paragraph type
            else ui.TextWrapped(notice);
        }
        if (shown.Rows.Any(r => r is { Type: "field", Kind: "secret" })) Say(ui, TextInk.Orange, KilnText.T("server_windows.never_password"));
        if (wait is not null) SayWait(ui, wait);
        else if (shown.LastReply is { } reply) Say(ui, shown.LastOk ? TextInk.Green : TextInk.Red, reply);
        foreach (var r in shown.Rows) Row(ui, client, shown, r);
    }

    private static void Row(UiDraw ui, ServerUiClient client, ServerUiClient.Shown shown, ServerUiWire.Row r)
    {
        var id = "###kiln.sui.r." + r.Id;
        switch (r.Type)
        {
            case "text":
                var text = r.Text ?? "";
                if (InkOf(ServerUiWire.StyleOf(r.Style)) is { } ink) Say(ui, ink, text);
                // a heading: ImGui's separator line with its text, unless the text and the line's padding are wider than the
                // rows (it does not wrap: it would end in "…" and widen the rows): then the text wrapped over a plain separator
                else if (HeadingFits(ui.MeasureText(text).Width, ui.Cursor.AvailWidth, UiGameLook.Scale.Scale)) ui.Separator(text);
                else
                {
                    Say(ui, TextInk.Plain, text);
                    ui.Separator();
                }
                break;
            case "checklist":
                foreach (var c in r.Items ?? [])
                {
                    var (mark, checkInk) = ServerUiWire.CheckOf(c.State) switch
                    {
                        ServerCheckState.Done => ("[ok]", TextInk.Green),
                        ServerCheckState.Working => ("[..]", TextInk.Yellow),
                        ServerCheckState.Failed => ("[x]", TextInk.Red),
                        _ => ("[ ]", TextInk.Gray),
                    };
                    Say(ui, checkInk, mark + " " + c.Label);
                    if (c.Detail is { Length: > 0 } d)
                    {
                        var cursor = ui.Cursor;
                        ui.SetCursor(cursor.X + ui.MeasureText(mark + " ").Width, cursor.Y);
                        Say(ui, TextInk.Muted, d);
                        ui.SetCursor(cursor.X, ui.Cursor.Y);
                    }
                }
                break;
            case "field":
                var max = Math.Clamp(r.MaxBytes ?? 128, ServerUiWire.MinFieldBytes, ServerUiWire.MaxFieldBytes);
                FieldLabel(ui, r.Label ?? r.Id);
                if (r.Kind == "secret")
                {
                    var buf = SecretOf(r.Id, max);
                    ui.SecretField(id, buf, ui.Cursor.AvailWidth, out var st);
                    if ((st & UiItemState.Active) != 0) Typing(ui);
                    break;
                }
                var dr = DraftOf(r);
                var value = dr.Text;
                if (_look)
                {
                    // the game's field under its label (plate 14), as wide as the dialog, its text at the label's size
                    using (ServerDialogLook.FieldType(ui)) ui.TextBox(id, ref value, r.Hint ?? "", max, new UiWidgetOptions { Width = -1 });
                    if (ui.LastWidget.Active) Typing(ui);
                }
                else
                {
                    ui.TextField(id, ref value, max, width: ui.Cursor.AvailWidth);
                    if ((ui.LastItemState & UiItemState.Active) != 0) Typing(ui);
                }
                if (r.Kind == "number") value = new string(value.Where(ch => ch is '-' or (>= '0' and <= '9')).ToArray());
                dr.Text = value;
                if (!_look && r.Hint is { Length: > 0 } hint && value.Length == 0) Say(ui, TextInk.Muted, "  " + hint);
                break;
            case "choice":
                var opts = r.Options ?? [];
                if (opts.Length == 0) break;
                var dc = DraftOf(r);
                var index = Math.Clamp(dc.Choice, 0, opts.Length - 1);
                FieldLabel(ui, r.Label ?? r.Id);
                if (_look) ui.Dropdown(id, ref index, opts.Select(o => o.Label).ToList(), new UiWidgetOptions { Width = -1 });
                else
                {
                    ui.NextItemWidth(-1);
                    ui.Combo(id, ref index, opts.Select(o => o.Label).ToList());
                }
                dc.Choice = index;
                break;
            case "toggle":
                var dt = DraftOf(r);
                if (_look) ui.Toggle((r.Label ?? r.Id) + id, ref dt.On);
                else
                {
                    FieldLabel(ui, r.Label ?? r.Id);
                    ui.Checkbox(id, ref dt.On);
                }
                break;
            case "button":
                if (_foot) Foot.Add(r);  // the shell's dialog: the server's buttons go in its foot (DrawPickedFoot)
                else Button(ui, client, shown, r, id);
                break;
            case "link":
                Link(ui, shown, r, id);
                break;
            case "table":
                var cols = r.Columns ?? [];
                if (cols.Length == 0) break;
                if (ui.BeginTable("kiln.sui.t." + r.Id, cols))
                {
                    // each cell wrapped at its column's width (the columns share the table's width)
                    foreach (var line in r.Cells ?? [])
                    {
                        ui.NextRow();
                        foreach (var cell in line.Take(cols.Length))
                            if (ui.NextColumn()) Say(ui, TextInk.Plain, cell);
                    }
                    ui.EndTable();
                }
                break;
        }
    }

    private static void FieldLabel(UiDraw ui, string text)
    {
        if (_look) ServerDialogLook.FieldLabel(ui, text);
        else Say(ui, TextInk.Plain, text);
    }

    private static void Button(UiDraw ui, ServerUiClient client, ServerUiClient.Shown shown, ServerUiWire.Row r, string id)
    {
        if (_confirming == r.Id)
        {
            ui.TextWrapped(r.Confirm ?? "");
            // Keep short answers side by side, in each look's original order; long translations get whole rows.
            var no = KilnText.T("server_windows.confirm_no");
            var yes = KilnText.T("server_windows.confirm_yes");
            var inline = ServerDialogLook.AnswersFit(ui, no, yes, _look);
            if (_look)
            {
                if (ServerDialogLook.RowButton(ui, no, id + ".no", true, defaultFocus: true, fit: inline))
                    _confirming = null;
                if (inline) ui.SameLine();
                if (ServerDialogLook.RowButton(ui, yes, id + ".yes", true,
                    r.Danger == true ? UiButtonKind.Destructive : UiButtonKind.Primary, fit: inline))
                {
                    _confirming = null;
                    Send(client, shown, r);
                }
                return;
            }
            if (ServerDialogLook.RowButton(ui, yes, id + ".yes", false)) { _confirming = null; Send(client, shown, r); }
            if (inline) ui.SameLine();
            if (ServerDialogLook.RowButton(ui, no, id + ".no", false)) _confirming = null;
            return;
        }
        var pressed = ServerDialogLook.RowButton(ui, r.Label ?? r.Id, id, _look,
            r.Danger == true ? UiButtonKind.Destructive : UiButtonKind.Secondary, disabled: shown.Waiting);
        if (!pressed || shown.Waiting) return;
        if (r.Confirm is { Length: > 0 }) _confirming = r.Id;
        else Send(client, shown, r);
    }

    private static void Send(ServerUiClient client, ServerUiClient.Shown shown, ServerUiWire.Row button)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        var toggles = new Dictionary<string, bool>(StringComparer.Ordinal);
        var secrets = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        foreach (var rowId in button.Sends ?? [])
        {
            if (shown.Rows.FirstOrDefault(x => x.Id == rowId) is not { } row) continue;
            switch (row.Type)
            {
                case "field" when row.Kind == "secret":
                    var buf = SecretOf(row.Id, Math.Clamp(row.MaxBytes ?? 128, ServerUiWire.MinFieldBytes, ServerUiWire.MaxFieldBytes));
                    var len = Array.IndexOf(buf, (byte)0);
                    secrets[rowId] = buf.AsMemory(0, len < 0 ? buf.Length - 1 : len);
                    break;
                case "field":
                    texts[rowId] = DraftOf(row).Text;
                    break;
                case "choice" when row.Options is { Length: > 0 } o:
                    texts[rowId] = o[Math.Clamp(DraftOf(row).Choice, 0, o.Length - 1)].Value;
                    break;
                case "toggle":
                    toggles[rowId] = DraftOf(row).On;
                    break;
            }
        }
        client.Submit(shown.Key, button.Id, texts, toggles, secrets, out var problem);
        ClearSecrets();  // sealed (or refused): the plaintext goes now
        if (problem is not null) Hud.Toast(KilnText.T("server_windows.not_sent", ("why", problem)), ToastKind.Warning, 6);
    }

    private static void Link(UiDraw ui, ServerUiClient.Shown shown, ServerUiWire.Row r, string id)
    {
        var label = r.Label ?? r.Id;
        string? url = r.Url;
        if (url is null)
        {
            // a Sensitive link: its host (read from the scheme and authority alone when the page came) and "…" until Show;
            // the URL becomes a string only for Show, Open and Copy
            if (ServerUiClient.Shared.LinkHost(shown.Key, r.Id) is not { } host) return;
            var show = ShownLinks.Contains(r.Id);
            // the line wrapped (a long link breaks anywhere), its buttons on a line of their own under it: after a wrapped
            // line, SameLine would put them past its last line's end, over the window's edge
            Say(ui, TextInk.Plain, LinkLine(label, show ? Plain(shown, r.Id) ?? "" : host + " …"));
            if (ServerDialogLook.RowButton(ui, show ? KilnText.T("server_windows.hide") : KilnText.T("server_windows.show"), id + ".show", false, small: true))
                if (!ShownLinks.Add(r.Id)) ShownLinks.Remove(r.Id);
            ServerDialogLook.SameLineButton(ui, KilnText.T("server_windows.open_browser"));
        }
        else Say(ui, TextInk.Plain, LinkLine(label, url));
        if (ServerDialogLook.RowButton(ui, KilnText.T("server_windows.open_browser"), id + ".open", false, small: true) && (url ?? Plain(shown, r.Id)) is { } open) _ = Client.OpenUrl(open);
        ServerDialogLook.SameLineButton(ui, KilnText.T("server_windows.copy"));
        // the clipboard gets the link's ASCII form, as Client.OpenUrl's Copy does
        if (ServerDialogLook.RowButton(ui, KilnText.T("server_windows.copy"), id + ".copy", false, small: true) && (url ?? Plain(shown, r.Id)) is { } copy)
            Hud.Toast(ClipboardText.Set(UrlRules.Canonical(copy) ?? copy) ? KilnText.T("server_windows.copied") : KilnText.T("server_windows.copy_failed"), ToastKind.Info, 3);
    }

    // ---- text: every line wraps -------------------------------------------------------------------------------------

    /// <summary>The ink of a line of text the view draws. Every line goes through <see cref="Say"/>, which wraps it at the
    /// width of the rows (kiln#185, since 0.2.0-dev.32.20: muted, coloured and link lines were one ImGui line each and ran
    /// past the window's right edge).</summary>
    internal enum TextInk { Plain, Muted, Green, Yellow, Orange, Red, Gray }

    /// <summary>The ink of a text row's style; null for a heading (a separator line).</summary>
    internal static TextInk? InkOf(ServerTextStyle style) => style switch
    {
        ServerTextStyle.Heading => null,
        ServerTextStyle.Muted => TextInk.Muted,
        ServerTextStyle.Success => TextInk.Green,
        ServerTextStyle.Warning => TextInk.Orange,
        ServerTextStyle.Error => TextInk.Red,
        _ => TextInk.Plain,
    };

    /// <summary>The colour an ink pushes over the look's text colour; null: the look's own. Muted is the disabled text of
    /// Kiln's look (the Muted token at 75 %, as ImGui's TextDisabled draws it there).</summary>
    internal static Color? ColorOf(TextInk ink)
    {
        switch (ink)
        {
            case TextInk.Muted:
                var m = UiGameLook.Tokens[UiToken.Muted];
                return m.WithAlpha((byte)(m.A * 3 / 4));
            case TextInk.Green: return Color.Green;
            case TextInk.Yellow: return Color.Yellow;
            case TextInk.Orange: return Color.Orange;
            case TextInk.Red: return Color.Red;
            case TextInk.Gray: return Color.Gray;
            default: return null;
        }
    }

    /// <summary>A line of text in its ink, wrapped at the width of the rows (ImGui breaks a word longer than the line, a long
    /// link too, anywhere). The one way the view draws text.</summary>
    private static void Say(UiDraw ui, TextInk ink, string text)
    {
        if (ColorOf(ink) is not { } c)
        {
            ui.TextWrapped(text);
            return;
        }
        using (ui.PushColor(UiColorSlot.Text, c)) ui.TextWrapped(text);
    }

    /// <summary>The padding on each side of a heading's text in ImGui's separator line, in units (its SeparatorTextPadding:
    /// ImGui's 20 pixels, Kiln's token look 20 units).</summary>
    internal const float HeadingPad = 20;

    /// <summary>A heading <paramref name="textWidth"/> pixels wide fits on a separator line in <paramref name="avail"/> pixels
    /// (its padding on both sides at <paramref name="scale"/> pixels per unit included).</summary>
    internal static bool HeadingFits(float textWidth, float avail, float scale) =>
        textWidth + 2 * HeadingPad * (scale is > 0 and < 100 ? scale : 1) <= avail;

    /// <summary>A link row's line: its label and the link (or its host and "…" until Show).</summary>
    internal static string LinkLine(string label, string shown) => $"{label}: {shown}";

    private static string? Plain(ServerUiClient.Shown shown, string row)
    {
        string? s = null;
        ServerUiClient.Shared.WithLink(shown.Key, row, b => s = Encoding.UTF8.GetString(b));
        return s;
    }

    private static void Typing(UiDraw ui)
    {
        _typing = true;
        _typingFrame = ui.FrameNumber;
    }

    // ---- drafts and secret buffers -----------------------------------------------------------------------------------

    private static Draft DraftOf(ServerUiWire.Row r)
    {
        if (!Drafts.TryGetValue(r.Id, out var d)) Drafts[r.Id] = d = Fresh(r);
        return d;
    }

    private static Draft Fresh(ServerUiWire.Row r) => r.Type switch
    {
        "toggle" => new Draft { On = r.On ?? false, ServerValue = (r.On ?? false) ? "1" : "0" },
        "choice" => new Draft { Choice = Math.Max(0, Array.FindIndex(r.Options ?? [], o => o.Value == r.Value)), ServerValue = r.Value },
        _ => new Draft { Text = r.Value ?? "", ServerValue = r.Value },
    };

    /// <summary>A new revision: drafts of rows that are gone, or whose value the server changed, start again; secret
    /// buffers of rows that are gone are cleared.</summary>
    private static void Reconcile(ServerUiClient.Shown shown)
    {
        var rows = shown.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var key in Drafts.Keys.ToList())
        {
            if (!rows.TryGetValue(key, out var r)) { Drafts.Remove(key); continue; }
            var serverValue = r.Type == "toggle" ? ((r.On ?? false) ? "1" : "0") : r.Value;
            if (serverValue != Drafts[key].ServerValue) Drafts[key] = Fresh(r);
        }
        foreach (var key in Secrets.Keys.ToList())
            if (!rows.TryGetValue(key, out var r) || r is not { Type: "field", Kind: "secret" })
            {
                CryptographicOperations.ZeroMemory(Secrets[key]);
                Secrets.Remove(key);
            }
        ShownLinks.Clear();
        _confirming = null;
    }

    private static byte[] SecretOf(string row, int maxBytes)
    {
        if (Secrets.TryGetValue(row, out var b) && b.Length == maxBytes + 1) return b;
        if (b is not null) CryptographicOperations.ZeroMemory(b);
        return Secrets[row] = GC.AllocateArray<byte>(maxBytes + 1, pinned: true);
    }

    private static void ClearSecrets()
    {
        foreach (var b in Secrets.Values) CryptographicOperations.ZeroMemory(b);
    }

    private static void ClearAll()
    {
        ClearSecrets();
        Secrets.Clear();
        ShownLinks.Clear();
        _confirming = null;
    }

    /// <summary>Closes the window the player had picked: it goes on the server too, with its links and secrets here.</summary>
    private static void Close()
    {
        if (_selected is { } key) ServerUiClient.Shared.Close(key);
        _selected = null;
        Drafts.Clear();
        ClearAll();
        _pageVersion = -1;
        _pageRevision = 0;
    }
}
