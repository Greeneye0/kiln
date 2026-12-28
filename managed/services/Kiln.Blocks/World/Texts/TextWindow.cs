// SPDX-License-Identifier: MIT
// The client's half of placed texts (since 1.0): the window a player types in, and the texts the server told of, handed to
// Kiln.Ui's SurfaceTexts for drawing.
using System.Globalization;
using System.Numerics;

namespace Kiln;

/// <summary>The window a player types in, in the look the player chose (the game's by default). It closes when the server took the text;
/// a refusal shows in it, so nothing typed is lost. With a mouse it is <see cref="TextEditor"/>'s: it opens with room for every line, and
/// the player can make it larger or smaller. With a controller it is the letter board, as large as that needs.</summary>
internal static class TextWindow
{
    internal const long AnswerWaitMs = 10_000;
    private static readonly object Gate = new();
    private static UiWindow? _window, _padWindow;
    private static TextEditor? _editor;
    private static int _fits;
    private static TextAsk? _ask;
    private static string _text = "", _told = "";
    private static bool _waiting, _focus, _pads;
    private static UiLetterBoard? _pad;
    private static long _sentAt;

    internal static void Show(TextAsk ask)
    {
        if (!Ui.Available) return;
        var pads = UiWidgets.Input.Device == UiInputDevice.Gamepad;
        UiWindow? w, other;
        lock (Gate)
        {
            _ask = ask;
            _text = ask.Text;
            _told = "";
            _waiting = false;
            _focus = true;
            _pads = pads;
            _editor = new(ask);
            _pad?.Close();
            _pad = null;
            (w, other) = pads ? (_padWindow, _window) : (_window, _padWindow);
        }
        if (other is not null) other.Open = false;
        if (w is null)
        {
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // Kiln's own window
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();
                w = Ui.Window(ask.Title, Draw, pads
                    ? new UiWindowOptions { Width = 460, Position = (0.5f, 0.45f), AutoResize = true, StartOpen = false, PlacementId = "kiln-text-pad" }
                    : new UiWindowOptions { Width = 860, Height = 460, Position = (0.5f, 0.45f), StartOpen = false, PlacementId = "kiln-text", RememberPlacement = true });
            }
            finally { ModContext.CurrentMod = outer; }
            lock (Gate) (pads ? ref _padWindow : ref _window) = w;
        }
        // its size is Kiln's until the player drags a corner; what it needs is known once it was drawn
        var fits = pads || w.Placer.SizedByPlayer ? 0 : 3;
        lock (Gate) _fits = fits;
        if (fits > 0) w.Placer.Fit(860, 460);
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
                    (close, _ask) = (_pads ? _padWindow : _window, null);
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
        UiWindow? w, pads;
        lock (Gate)
        {
            (w, pads, _ask, _waiting) = (_window, _padWindow, null, false);
            _pad?.Close();
            _pad = null;
        }
        if (w is not null) w.Open = false;
        if (pads is not null) pads.Open = false;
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
        var most = TextEditor.Most(ask);
        UiLetterBoard? pad;
        TextEditor? editor;
        lock (Gate)
        {
            if (_ask != ask) return;
            if (_focus && _pads)
            {
                _pad = new UiLetterBoard(most);
                _pad.Open(text);
            }
            (pad, editor, _focus) = (_pad, _editor, false);
        }
        if (pad is null)
        {
            if (editor is null) return;
            if (d.KeyPressed(UiKey.Escape, claim: true) || d.KeyPressed(UiKey.GamepadB, claim: true)) { Close(); return; }
            editor.Draw(d, ref text, most, (ui, now) => Under(ui, ask, now, told, waiting, pad: false));
            Fit(d, editor);
            return;
        }
        var result = pad.Draw(d, TextTexts.Confirm.ToString());
        if (result == UiLetterBoardResult.Cancelled) { Close(); return; }
        var over = Under(d, ask, pad.Text, told, waiting, pad: true);
        if (result == UiLetterBoardResult.Submitted && !over && !waiting) Confirm(TextNet.SendWrite, Environment.TickCount64, ask);
    }

    // Takes the text over, and what stands under it. True: it is too long to go.
    private static bool Under(UiDraw d, TextAsk ask, string text, string told, bool waiting, bool pad)
    {
        lock (Gate)
        {
            if (_ask != ask) return true;
            if (!waiting) _text = text;
        }
        var (words, over) = TextEditor.Count(text, ask);
        if (over) d.Text(new Color(230, 90, 70), words);
        else d.TextDisabled(words);
        if (told.Length > 0) d.TextWrapped(told);
        if (pad) return over;
        if (d.Button($"{TextTexts.Confirm}##kiln-text-ok") && !over && !waiting) Confirm(TextNet.SendWrite, Environment.TickCount64, ask);
        d.SameLine();
        if (d.Button($"{TextTexts.Cancel}##kiln-text-no")) Close();
        return over;
    }

    /// <summary>The window as large as the sign's lines need and the screen has room for, in Kiln's pixels at scale 1.</summary>
    internal static (float Width, float Height) SizeFor(float em, float wanted, float scale, float screenWidth, float screenHeight) =>
        (MathF.Floor(MathF.Min(em * 50, screenWidth * 0.94f) / scale), MathF.Floor(MathF.Min(wanted, screenHeight * 0.9f) / scale));

    // The first frames measure: how high the buttons stand depends on how wide the window is.
    private static void Fit(UiDraw d, TextEditor editor)
    {
        UiWindow? w;
        lock (Gate)
        {
            if (_fits == 0) return;
            _fits--;
            w = _window;
        }
        var screen = Ui.Status;
        if (w is null || screen.Width == 0 || screen.Height == 0) return;
        var size = SizeFor(d.Cursor.FontSize, editor.Wanted, d.Scale, screen.Width, screen.Height);
        var now = d.OuterWindowRect;
        if (MathF.Abs(now.Width - size.Width * d.Scale) > 1 || MathF.Abs(now.Height - size.Height * d.Scale) > 1) w.Placer.Fit(size.Width, size.Height);
    }

    internal static void MarkForTests(int from, int to)
    {
        lock (Gate) _editor?.Apply(ref _text, new(_text, from, to));
    }

    /// <summary>The middle of a button or paint of the window as drawn last.</summary>
    internal static (float X, float Y) PlaceForTests(string id)
    {
        lock (Gate) return _editor!.Places[id];
    }

    internal static void PickForTests()
    {
        lock (Gate) if (_editor is { } e) e.Picking = true;
    }

    internal static void ResetForTests()
    {
        Close();
        lock (Gate) (_window, _padWindow, _editor, _ask, _text, _told, _waiting, _focus, _fits) = (null, null, null, null, "", "", false, false, 0);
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
        return new SurfaceText(Key((row.Entity, row.Style)),
            new WorldPosition(row.Pose.Position.X + at.X, row.Pose.Position.Y + at.Y, row.Pose.Position.Z + at.Z),
            Vector3.Normalize(r), Vector3.Normalize(u), normal, r.Length(), u.Length(), s.Drawn, row.Text);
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
