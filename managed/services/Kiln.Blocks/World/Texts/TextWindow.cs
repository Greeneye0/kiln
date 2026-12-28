// SPDX-License-Identifier: MIT
// The client's half of placed texts (since 1.0): the window a player types in, and the texts the server told of, handed to
// Kiln.Ui's SurfaceTexts for drawing.
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Kiln;

/// <summary>The window a player types in, in the look the player chose (the game's by default). It closes when the server took the text;
/// a refusal shows in it, so nothing typed is lost.</summary>
internal static class TextWindow
{
    internal const long AnswerWaitMs = 10_000;
    private static readonly object Gate = new();
    private static UiWindow? _window;
    private static TextAsk? _ask;
    private static string _text = "", _told = "";
    private static bool _waiting, _focus, _caret;
    private static UiLetterBoard? _pad;
    private static long _sentAt;

    internal static void Show(TextAsk ask)
    {
        if (!Ui.Available) return;
        UiWindow? w;
        lock (Gate)
        {
            _ask = ask;
            _text = ask.Text;
            _told = "";
            _waiting = false;
            _focus = _caret = true;
            _pad?.Close();
            _pad = null;
            w = _window;
        }
        if (w is null)
        {
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // Kiln's own window
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();
                w = Ui.Window(ask.Title, Draw, new UiWindowOptions { Width = 460, Position = (0.5f, 0.45f), AutoResize = true, StartOpen = false, PlacementId = "kiln-text" });
            }
            finally { ModContext.CurrentMod = outer; }
            lock (Gate) _window = w;
        }
        w.Title = ask.Title;
        w.Open = true;
    }

    /// <summary>The server's word: taken, or why not. Token 0 belongs to no window (the player may not write there at all).</summary>
    internal static void Answered(TextAnswer a)
    {
        UiWindow? close = null;
        lock (Gate)
        {
            if (a.Token != 0 && _ask?.Token != a.Token) return;
            if (a.Token != 0)
            {
                _waiting = false;
                if (a.Ok)
                {
                    (close, _ask) = (_window, null);
                    _pad?.Close();
                    _pad = null;
                }
                else _told = a.Text;
            }
        }
        if (close is not null) close.Open = false;
        if (a.Token == 0 && a.Text.Length > 0 && Ui.Available) Hud.Toast(a.Text, ToastKind.Warning, 5);
    }

    internal static void Close()
    {
        UiWindow? w;
        lock (Gate)
        {
            (w, _ask, _waiting) = (_window, null, false);
            _pad?.Close();
            _pad = null;
        }
        if (w is not null) w.Open = false;
    }

    /// <summary>What the button does (tests press it without a screen).</summary>
    internal static void Confirm(Func<TextWrite, bool> send, long now, TextAsk? expected = null)
    {
        TextWrite m;
        lock (Gate)
        {
            if (_ask is null || _waiting || expected is not null && expected != _ask) return;
            m = new TextWrite(_ask.Token, _text);
            (_waiting, _sentAt, _told) = (true, now, "");
        }
        if (send(m)) return;
        lock (Gate) if (_ask?.Token == m.Token) (_waiting, _told) = (false, TextTexts.NotSent.ToString());
    }

    /// <summary>No answer: the player gets their button back.</summary>
    internal static void Expire(long now)
    {
        lock (Gate)
            if (_waiting && now - _sentAt > AnswerWaitMs) (_waiting, _told) = (false, TextTexts.NotSent.ToString());
    }

    internal static (TextAsk? Ask, string Text, string Told, bool Waiting) State { get { lock (Gate) return (_ask, _text, _told, _waiting); } }

    internal static void TypeForTests(string text) { lock (Gate) _text = text; }

    private static void Draw(UiDraw d)
    {
        Expire(Environment.TickCount64);
        var (ask, text, told, waiting) = State;
        if (ask is null)
        {
            Close();
            return;
        }
        // Do not take a keystroke meant for chat. Keep both the draft and the focus request.
        if (UiNative.ChatInput() is not null) return;
        // A replacement window must not inherit the active buffer, undo history or capacity of the old one.
        using var id = d.Id(ask.Token.ToString(CultureInfo.InvariantCulture));
        var most = Math.Min(Math.Max(ask.Letters * 4 + ask.Lines, Encoding.UTF8.GetByteCount(ask.Text)) + 64, 1 << 16);
        var controller = UiWidgets.Input.Device == UiInputDevice.Gamepad;
        UiLetterBoard? pad;
        bool focus, caret;
        lock (Gate)
        {
            if (_ask != ask) return;
            if (_focus && controller)
            {
                _pad = new UiLetterBoard(most);
                _pad.Open(text);
            }
            (focus, caret, pad, _focus) = (_focus, _caret, _pad, false);
        }
        bool submit = false;
        if (pad is not null)
        {
            var result = pad.Draw(d, TextTexts.Confirm.ToString());
            if (result == UiLetterBoardResult.Cancelled) { Close(); return; }
            submit = result == UiLetterBoardResult.Submitted;
            text = pad.Text;
        }
        else
        {
            if (d.KeyPressed(UiKey.Escape, claim: true) || d.KeyPressed(UiKey.GamepadB, claim: true)) { Close(); return; }
            if (focus) d.FocusKeyboardHere();
            if (ask.Lines == 1) d.InputText("##kiln-text", ref text, most);
            else d.InputMultiline("##kiln-text", ref text, most, -1, Math.Clamp(ask.Lines, 2, 12) * 24 * d.Scale + 12 * d.Scale);
            if (caret && TextGlyphs.CaretEnd()) lock (Gate) if (_ask == ask) _caret = false;
        }
        lock (Gate)
        {
            if (_ask != ask) return;
            if (!waiting) _text = text;
        }
        var count = PlainText.Letters(PlainText.Of(text, 20_000, ask.Lines));
        var words = string.Format(CultureInfo.CurrentCulture, TextTexts.Letters.ToString(), count, ask.Letters);
        var over = count > ask.Letters;
        if (over) d.Text(new Color(230, 90, 70), words);
        else d.TextDisabled(words);
        if (told.Length > 0) d.TextWrapped(told);
        if (pad is null) submit = d.Button($"{TextTexts.Confirm}##kiln-text-ok");
        if (submit && !over && !waiting) Confirm(TextNet.SendWrite, Environment.TickCount64, ask);
        if (pad is not null) return;
        d.SameLine();
        if (d.Button($"{TextTexts.Cancel}##kiln-text-no")) Close();
    }

    internal static void ResetForTests()
    {
        Close();
        lock (Gate) (_window, _ask, _text, _told, _waiting, _focus) = (null, null, "", "", false, false);
    }
}

/// <summary>What the server told this game, turned into rectangles in the world for Kiln.Ui's SurfaceTexts.</summary>
internal static class PlacedTextView
{
    private static readonly object Gate = new();
    private static readonly Dictionary<uint, TextStyleRow> Styles = [];
    private static readonly Dictionary<(uint Entity, uint Style), PlacedTextRow> Rows = [];
    private static uint _session;
    private static bool _watching;

    /// <summary>Where the texts are drawn (tests take their own).</summary>
    internal static ISurfaceTexts Drawing = SurfaceTexts.Shared;

    internal static SurfaceTextStats Stats => Drawing.Stats;

    internal static void Apply(TextUpdate m)
    {
        bool watch;
        lock (Gate)
        {
            if (m.Reset) Clear();
            foreach (var s in m.Styles) if (s.Sound) Styles[s.Id] = s;
            foreach (var key in m.Gone)
                if (Rows.Remove(key)) Drawing.Remove(Key(key));
            foreach (var row in m.Rows)
            {
                var key = (row.Entity, row.Style);
                if (!row.Sound || !Styles.TryGetValue(row.Style, out var style)) continue;
                Rows[key] = row;
                Drawing.Set(Place(row, style));
            }
            watch = Rows.Count > 0;
        }
        if (watch) Watch();
    }

    /// <summary>The connection closed: another server's texts must not hang in the next world.</summary>
    internal static void Left()
    {
        lock (Gate) Clear();
        TextWindow.Close();
    }

    private static void Clear()
    {
        Styles.Clear();
        Rows.Clear();
        Drawing.Clear();
        _session = 0;
    }

    // Also without a word from the network: the client's world ended or another began.
    private static void Watch()
    {
        lock (Gate)
        {
            if (_watching || !Client.Available || !Client.IsClient) return;
            _watching = true;
        }
        ModAttribution.WithoutModFlow(() =>
        {
            Client.Tick += static (in TickInfo t) => { if (t.Step % 25 == 7) World(Client.InGame ? Client.ClientWorldSession : 0); };
            return true;
        });
    }

    internal static void World(uint session)
    {
        lock (Gate)
        {
            if (Rows.Count == 0 || session == 0) return;  // a joining player's rows come before the world does
            if (_session == 0) _session = session;
            else if (_session != session) Clear();
        }
    }

    private static ulong Key((uint Entity, uint Style) k) => (ulong)k.Entity << 32 | k.Style;

    /// <summary>The rectangle a text stands in. As a reader in front of it sees it: to the right is Facing x Up in the game's axes.</summary>
    internal static SurfaceText Place(PlacedTextRow row, TextStyleRow s)
    {
        var turn = Quaternion.Normalize(row.Pose.Rotation);
        Vector3 Turned(Vector3 v) => Vector3.Transform(v * row.Pose.Scale, turn);
        var facing = Vector3.Normalize(s.Facing);
        var up = Vector3.Normalize(s.Up - facing * Vector3.Dot(s.Up, facing));
        var right = Vector3.Cross(facing, up);
        var at = Turned(s.At);
        Vector3 r = Turned(right), u = Turned(up);
        var normal = Vector3.Normalize(Vector3.Cross(u, r));
        // a mirrored thing (one negative scale) turns the cross product round, never the side its board faces
        if (Vector3.Dot(normal, Turned(facing)) < 0) normal = -normal;
        var c = s.Color;
        return new SurfaceText(Key((row.Entity, row.Style)),
            new WorldPosition(row.Pose.Position.X + at.X, row.Pose.Position.Y + at.Y, row.Pose.Position.Z + at.Z),
            Vector3.Normalize(r), Vector3.Normalize(u), normal, r.Length(), u.Length(),
            new SurfaceTextStyle(s.Font, new Color((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c), s.Width, s.Height, s.LetterSize, s.Smallest,
                s.Lines, s.Wrap, s.Align, s.Glows, s.SurfaceBrightness, s.SeenFrom, s.DepthBias), row.Text);
    }

    internal static void ResetForTests(ISurfaceTexts? drawing = null)
    {
        lock (Gate)
        {
            Styles.Clear();
            Rows.Clear();
            _session = 0;
        }
        Drawing = drawing ?? SurfaceTexts.Shared;
    }
}
