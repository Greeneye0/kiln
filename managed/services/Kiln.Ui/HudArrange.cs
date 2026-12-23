// SPDX-License-Identifier: MIT
// The arrange mode of Kiln's own HUD editor: a Kiln screen over the play view with no dimming and the pointer, holding the
// exclusive HudArrangement lease for its whole life (HudPanels.BeginForKiln). It draws an outline and a small label over every
// entry that has a rectangle (the game's HUD parts, mods' panels, the shared line boxes), the selected one in gold, hidden ones
// dashed and dimmed; a panel at the side lists every entry (those without a rectangle greyed with the reason), shows the
// selection's numbers with steppers, the hide and snap switches and Apply, Cancel, Reset. Mouse: click picks the smallest
// rectangle under the pointer, a drag moves with the grab offset (snapping to the display's edges and centre lines and to other
// entries, Alt bypasses), the wheel over the selection scales by 0.05. Keyboard: arrows nudge 1 (Shift 10), + and - scale, H hide,
// R reset, Tab cycles, Enter applies, Esc closes (asking first with unsaved changes). Controller: D-pad or LB / RB pick, the left
// stick moves, the triggers scale, A applies, B backs out, X hides, Y resets the selection, View resets all, Menu toggles snap.
// The player's own bars (health, mana, stamina) are three more entries when the bar edits work and the game draws the bar
// (HudBarsArrange.cs): dragged, nudged and reset like panels, never scaled or hidden here (the HUD page does that), and Apply saves
// them with the panels. Nothing is saved until Apply; Cancel, closing and the game unloading drop the draft (the lease does). While it is open Kiln has
// the mouse and keyboard, so the player cannot act in the world with them. The model (selection, hit test, drag, snap, nudge,
// scale, dirty) is HudEditorModel.cs and HudArrangeController.cs; this file reads the devices and draws. Render thread, apart
// from Open (any thread) and the wheel and key listener (the window thread).
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface

namespace Kiln;

/// <summary>What <see cref="HudArrange.Open"/> did.</summary>
internal enum HudOpenResult
{
    /// <summary>The arrange mode is open (the lease is Kiln's).</summary>
    Opened = 0,
    /// <summary>It was open already.</summary>
    AlreadyOpen = 1,
    /// <summary>The HUD cannot be arranged here (a server, no overlay).</summary>
    Unavailable = 2,
    /// <summary>A mod's HUD editor holds the lease.</summary>
    Busy = 3,
    /// <summary>The game is not at the play view (the pause menu, the inventory ...): there is no HUD to arrange over.</summary>
    NotInPlay = 4,
    /// <summary>No world is played.</summary>
    NoWorld = 5,
}

/// <summary>The arrange mode.</summary>
internal static class HudArrange
{
    /// <summary>The key binding that opens it during play ("Arrange the HUD", unbound until the player gives it a key).</summary>
    internal const string KeyId = "kiln.hud";

    private static UiScreen? _screen;
    private static volatile Session? _session;
    private static int _relabelHooked;
    private static readonly object Lock = new();

    /// <summary>Tests and the UI preview: what the game's screen is, whether a world is played, and the lease to hold.</summary>
    internal static Func<ScreenKind> ScreenNow = static () => Ui.Screens.Current.Kind;
    internal static Func<bool> InWorld = static () => Client.InGame;
    internal static Func<IHudLease?> BeginLease = static () => KilnLease.Begin();
    internal static Func<HudPageData> ReadNow = static () => PageHud.Read();
    internal static Func<bool> HudAvailable = static () => Hud.Available;

    /// <summary>Tests and the UI preview: where the player's bars are saved and shown, and how the game drew them (the anchors by
    /// bar and the UI frame they are from; none when unavailable).</summary>
    internal static Func<IBarsBackend> BarsBackend = static () => PageHud.BarsBackend;
    internal static Func<(PlayerBarAnchor[]? Anchors, ulong Frame)> BarAnchors = static () =>
    {
        var anchors = new PlayerBarAnchor[4];
        var frame = Ui.PlayerBars.CopyAll(anchors);
        return frame == 0 ? (null, 0) : (anchors, frame);
    };

    /// <summary>The UI preview: draws a stand-in for the game's HUD under the outlines (the preview has no game).</summary>
    internal static Action<UiDraw>? Underlay;

    /// <summary>The arrange mode is open.</summary>
    internal static bool IsOpen => _session is not null;

    /// <summary>The key's name as the Keys page shows it, or empty when it has none.</summary>
    internal static string KeyName() => KeyBindings.Find(KeyId) is { } b
        ? FormatKey(b.Keys, UiWidgets.Input.Device == UiInputDevice.Gamepad)
        : "";

    /// <summary>Formats the arrange key's slots for the active input device: the controller binding (in the player's glyph
    /// words) when a controller was used last and has one, else the keyboard/mouse key on the current keyboard layout (or the
    /// controller binding if it is the only one). Empty when unbound (pure: tests).</summary>
    internal static string FormatKey(KeySlots keys, bool gamepad)
    {
        var chord = gamepad && !keys.Pad.IsNone ? keys.Pad : keys.Key;
        return chord.IsNone ? "" : chord.IsPad ? KeysModel.PadWords(chord) : KeyLayout.Show(chord);
    }

    /// <summary>Registers the key binding "Arrange the HUD" as Kiln's own (Kiln.Ui starting; unbound by default, like Kiln's
    /// other actions but the menu's own key).</summary>
    internal static void RegisterKey()
    {
        KeyBindings.Register(KeyId, "None", OpenFromKey, KilnText.T("hudarrange.key"));
        HookRelabel();
    }

    private static void HookRelabel()
    {
        if (Interlocked.Exchange(ref _relabelHooked, 1) == 0) KilnText.Changed += Relabel;
    }

    // Kiln's language changed: the Keys page's description and the arrange screen's title follow it (ImGui id stays).
    private static void Relabel()
    {
        if (KeyBindings.Find(KeyId) is { } b) b.Description = KilnText.T("hudarrange.key");
        if (_screen is { } s) s.Title = KilnText.T("hudarrange.title") + "###kiln.hudarrange";
    }

    /// <summary>The key's press: opens the arrange mode, or says in a notice why not. A press while it is open asks to leave it as
    /// Esc does.</summary>
    internal static void OpenFromKey()
    {
        if (_session is { } s)
        {
            s.RequestBack();
            return;
        }
        var r = Open();
        if (r != HudOpenResult.Opened) UiEngine.AddToast(Words(r), ToastKind.Warning, 5);
    }

    /// <summary>What a refusal says, in the player's language.</summary>
    internal static string Words(HudOpenResult r) => r switch
    {
        HudOpenResult.Busy => KilnText.T("hudarrange.refused.busy"),
        HudOpenResult.NotInPlay => KilnText.T("hudarrange.refused.not_in_play"),
        HudOpenResult.NoWorld => KilnText.T("hudarrange.refused.no_world"),
        HudOpenResult.AlreadyOpen => KilnText.T("hudarrange.refused.open"),
        _ => KilnText.T("hudarrange.refused.unavailable"),
    };

    /// <summary>Opens the arrange mode over the play view when the game shows it: takes Kiln's lease, then opens the screen. The
    /// refusals say why (another editor holds the lease, the game shows a menu, no world, no overlay). Any thread.</summary>
    internal static HudOpenResult Open()
    {
        lock (Lock)
        {
            if (_session is not null) return HudOpenResult.AlreadyOpen;
            if (!HudAvailable()) return HudOpenResult.Unavailable;
            if (!InWorld()) return HudOpenResult.NoWorld;
            if (ScreenNow() != ScreenKind.InGame) return HudOpenResult.NotInPlay;
            var lease = BeginLease();
            if (lease is null) return Hud.IsArranging ? HudOpenResult.Busy : HudOpenResult.Unavailable;
            Session? session = null;
            try
            {
                session = new Session(new HudBarsArrange(lease, BarsBackend()));
                _session = session;
                EnsureScreen();
                _screen!.Open();
                if (!_screen.IsOpen)  // the overlay does not draw
                {
                    _session = null;
                    session.End();
                    return HudOpenResult.Unavailable;
                }
                return HudOpenResult.Opened;
            }
            catch
            {
                _session = null;
                if (session is not null) session.End();
                else lease.Cancel();
                throw;
            }
        }
    }

    // The screen is made once and reused: its title updates on language changes (Relabel). Kiln's own, so not the mod whose
    // tick or key happened to start it.
    private static void EnsureScreen()
    {
        if (_screen is not null) return;
        HookRelabel();
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            _screen = Ui.Screen(KilnText.T("hudarrange.title") + "###kiln.hudarrange", Draw, new UiScreenOptions
            {
                Width = Session.PanelWidth,
                Height = Session.PanelHeight,
                DimBackground = false,
                CloseOnEscape = false,
                CloseButton = false,
                RememberPlacement = true,
                PlacementId = "kiln-hud-arrange-2",  // the first panel was larger: its remembered place is not this one's
                Position = (0.89f, 0.7f),  // right edge, low: clear of the quest tracker's usual place
            });
            _screen.HostsConfirm = true;
            _screen.Closed += OnClosed;
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void OnClosed()
    {
        Session? s;
        lock (Lock)
        {
            s = _session;
            _session = null;
        }
        s?.End();
    }

    private static void Draw(UiDraw ui)
    {
        var s = _session;
        if (s is null)
        {
            ui.CloseScreen();
            return;
        }
        try
        {
            s.Frame(ui);
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, "the HUD arrange mode failed and closed (its draft is dropped): " + e);
            ui.CloseScreen();
        }
    }

    /// <summary>Tests: closes it as the screen's own close does.</summary>
    internal static void CloseForTests()
    {
        _screen?.Close();
        Session? s;
        lock (Lock)
        {
            s = _session;
            _session = null;
        }
        s?.End();
    }

    /// <summary>The controller's brain of the open arrange mode (tests and the preview read it), or null.</summary>
    internal static HudArrangeController? Controller => _session?.Controller;

    // ---- one opening ----

    private sealed class Session
    {
        internal const float PanelWidth = 420, PanelHeight = 900;

        private readonly HudBarsArrange _lease;
        private readonly UiKit _kit = new();
        private readonly UiScrollList _list = new();
        private readonly KeyListener? _listener;
        private int _wheel, _scaleKeys;  // the window thread's notches and + / - presses, taken each frame
        private UiRect _panel;  // the panel's rectangle as of the last frame: a press inside it is the panel's
        private bool _heldPrev, _firstFrame = true, _backAsked, _asking, _inline, _ended;
        private ConfirmRequest? _confirm;
        private PadButtons _padPrev;
        private readonly HudAccumulator _ax = new(), _ay = new(), _scale = new();
        private string? _dockedFor;
        private UiHint[][]? _hints;
        private bool _hintsPad;
        private int _hintsGeneration = -1;
        private float _hintsWidth;
        private const float HintRow = 36;  // a row of the hint bar, in units

        public Session(HudBarsArrange lease)
        {
            _lease = lease;
            Controller = new HudArrangeController(lease);
            // the wheel and + / - come as presses on the window thread (the wheel's notches are 0x100 up, 0x101 down)
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                _listener = KeyInput.Listen(OnKey, KeyListenFlags.Mouse);
            }
            finally { ModContext.CurrentMod = outer; }
        }

        public HudArrangeController Controller { get; }

        private bool OnKey(KeyPress p)
        {
            if (!p.Down || !p.Captured || p.TextInput) return false;
            switch (p.VirtualKey)
            {
                case 0x100: Interlocked.Increment(ref _wheel); break;
                case 0x101: Interlocked.Decrement(ref _wheel); break;
                case 0xBB or 0x6B: Interlocked.Increment(ref _scaleKeys); break;  // + and the numpad's
                case 0xBD or 0x6D: Interlocked.Decrement(ref _scaleKeys); break;  // - and the numpad's
            }
            return false;
        }

        /// <summary>The key pressed again, or Esc: leave, asking first when something is unsaved.</summary>
        public void RequestBack() => Volatile.Write(ref _backAsked, true);

        /// <summary>The screen closed (Apply, Cancel, discard, the game unloading): the draft goes unless it was applied, and the
        /// lease is let go.</summary>
        public void End()
        {
            if (_ended) return;
            _ended = true;
            Interlocked.Exchange(ref _confirm, null)?.Withdraw();
            if (Controller.Active) Controller.Cancel();
            _lease.Release();  // the saved bars again, also when the lease was taken away
            _listener?.Dispose();
        }

        // ---- a frame ----

        public void Frame(UiDraw ui)
        {
            var k = _kit.Begin(ui);
            if (_discard)
            {
                _discard = false;
                ui.CloseScreen();
                return;
            }
            if (!InWorld())  // the world went (a disconnect, the host stopped): nothing to arrange, the draft goes
            {
                ui.CloseScreen();
                return;
            }
            var data = ReadNow();
            if (_lease.Inner is KilnLease own) own.Use(data.Panels ?? Hud.Panels);
            var screen = new UiRect(0, 0, ui.Width, ui.Height);
            var (anchors, barFrame) = BarAnchors();
            var bars = _lease.Entries(anchors, barFrame, screen);
            Controller.Refresh(bars.Count == 0 ? data.Entries : [.. data.Entries, .. bars], screen);
            if (!Controller.Active)
            {
                UiEngine.AddToast(KilnText.T("hudarrange.lost"), ToastKind.Warning, 5);
                ui.CloseScreen();
                return;
            }
            var pad = PadInput.Available ? PadInput.Read() : default;
            var dt = Math.Clamp(ui.DeltaSeconds, 0f, 0.1f);
            var menuUp = Ui.MenuOpen;
            var paused = _asking || _inline || menuUp;
            if (_firstFrame)
            {
                _firstFrame = false;
                _heldPrev = ui.ButtonHeld(UiMouseButton.Left);  // the press that opened this is not ours
                _padPrev = pad.Buttons;
                Volatile.Write(ref _backAsked, false);
                Interlocked.Exchange(ref _wheel, 0);
                Interlocked.Exchange(ref _scaleKeys, 0);
            }
            else if (!paused)
            {
                if (Input(ui, k, pad, dt)) return;
            }
            else
            {
                if (Controller.Dragging) Controller.PointerUp();
                _heldPrev = ui.ButtonHeld(UiMouseButton.Left);
                _ax.Clear();
                _ay.Clear();
                _scale.Clear();
                Volatile.Write(ref _backAsked, false);
                Interlocked.Exchange(ref _wheel, 0);
                Interlocked.Exchange(ref _scaleKeys, 0);
                if (_inline && !menuUp && ui.KeyPressed(UiKey.Escape)) _inline = false;
            }
            _padPrev = pad.Buttons;
            if (!menuUp) DrawOverlay(ui, k);
            DrawPanel(ui, k, data.Inputs, paused);
            var (rx, ry, rw, rh) = ui.WindowRect;
            _panel = new UiRect(rx, ry, rw, rh);
            if (!menuUp) Dock(ui);
        }

        // ---- input ----

        private bool Input(UiDraw ui, UiKit k, PadState pad, float dt)
        {
            var c = Controller;
            var mods = ui.HeldMods;
            var shift = (mods & KeyMods.Shift) != 0;
            var alt = (mods & KeyMods.Alt) != 0;
            var heldPad = pad.Buttons;
            var pressed = heldPad & ~_padPrev;

            // the pointer: a press outside the panel picks and starts a drag; the drag follows the pointer; a release ends it
            var held = ui.ButtonHeld(UiMouseButton.Left);
            var pointer = ui.Pointer;
            var inPanel = pointer is { } pp && Inside(_panel, pp.X, pp.Y);
            if (held && !_heldPrev && pointer is { } down && !inPanel) c.PointerDown(down.X, down.Y);
            if (c.Dragging)
            {
                if (held && pointer is { } now) c.PointerMove(now.X, now.Y, alt);
                else c.PointerUp();
            }
            _heldPrev = held;

            // the wheel over the selection, a + or - key, the triggers
            var wheel = Interlocked.Exchange(ref _wheel, 0);
            if (wheel != 0 && pointer is { } wp && !inPanel && c.SelectedEntry is { HasRect: true } sel && Inside(sel.Rect, wp.X, wp.Y)) Steps(c, wheel);
            var keys = Interlocked.Exchange(ref _scaleKeys, 0);
            if (keys != 0) Steps(c, keys);
            if (pad.Connected)
            {
                var trig = HudPadMotion.Triggers(pad.LeftTrigger, pad.RightTrigger, dt);
                if (trig == 0) _scale.Clear();
                else
                {
                    var whole = _scale.Add(trig);
                    if (whole != 0) Steps(c, whole);
                }
            }
            else _scale.Clear();

            // keys: arrows nudge (the panel's own widgets never see them), Tab picks, H hides, R resets, Enter applies, Esc leaves
            int sx = 0, sy = 0;
            if (ui.KeyPressed(UiKey.Left, repeat: true, claim: true)) sx--;
            if (ui.KeyPressed(UiKey.Right, repeat: true, claim: true)) sx++;
            if (ui.KeyPressed(UiKey.Up, repeat: true, claim: true)) sy--;
            if (ui.KeyPressed(UiKey.Down, repeat: true, claim: true)) sy++;
            if (sx != 0 || sy != 0) c.Nudge(sx, sy, shift);
            if (ui.KeyPressed(UiKey.Tab, repeat: true, claim: true)) c.Cycle(shift ? -1 : 1);
            if (ui.KeyPressed(UiKey.H, claim: true)) c.ToggleHidden();
            if (ui.KeyPressed(UiKey.R, claim: true)) c.ResetSelected();
            var enter = ui.KeyPressed(UiKey.Enter, claim: true);
            var back = ui.KeyPressed(UiKey.Escape) | Volatile.Read(ref _backAsked);
            Volatile.Write(ref _backAsked, false);

            // the controller: D-pad or shoulder buttons pick, the left stick moves, face buttons act
            if (pad.Connected)
            {
                // claimed, so Kiln's own navigation of the panel does not also move its focus or activate a widget
                ui.KeyPressed(UiKey.GamepadDpadUp, claim: true);
                ui.KeyPressed(UiKey.GamepadDpadDown, claim: true);
                ui.KeyPressed(UiKey.GamepadDpadLeft, claim: true);
                ui.KeyPressed(UiKey.GamepadDpadRight, claim: true);
                ui.KeyPressed(UiKey.GamepadLB, claim: true);
                ui.KeyPressed(UiKey.GamepadRB, claim: true);
                ui.KeyPressed(UiKey.GamepadX, claim: true);
                ui.KeyPressed(UiKey.GamepadY, claim: true);
                ui.KeyPressed(UiKey.GamepadStart, claim: true);
                ui.KeyPressed(UiKey.GamepadBack, claim: true);
                ui.KeyPressed(UiKey.GamepadLT, claim: true);
                ui.KeyPressed(UiKey.GamepadRT, claim: true);
                ui.KeyPressed(UiKey.GamepadB, claim: true);
                if ((pressed & (PadButtons.Up | PadButtons.Left | PadButtons.LB)) != 0) c.Cycle(-1);
                if ((pressed & (PadButtons.Down | PadButtons.Right | PadButtons.RB)) != 0) c.Cycle(1);
                if ((pressed & PadButtons.X) != 0) c.ToggleHidden();
                if ((pressed & PadButtons.Y) != 0) c.ResetSelected();
                if ((pressed & PadButtons.Back) != 0) c.ResetAll();
                if ((pressed & PadButtons.Start) != 0) c.Snap = !c.Snap;
                enter |= (pressed & PadButtons.A) != 0;
                back |= (pressed & PadButtons.B) != 0;
                var (mx, my) = HudPadMotion.Stick(pad.LeftStick.X, pad.LeftStick.Y, dt, ui.Height);
                if (mx == 0) _ax.Clear();
                if (my == 0) _ay.Clear();
                if (c.SelectedEntry is { HasRect: true } e)
                {
                    // accumulate whole UI units for bars so slow stick tilts never get lost when a unit spans multiple pixels
                    var unit = HudBarItems.IsBar(e) ? _lease.UnitPixelsOf(e) : 1f;
                    int px = _ax.Add(mx / unit), py = _ay.Add(my / unit);
                    if (px != 0 || py != 0) c.MoveSelectionTo(e.Rect.X + px * unit, e.Rect.Y + py * unit);
                }
                else
                {
                    _ax.Clear();
                    _ay.Clear();
                }
            }
            else
            {
                _ax.Clear();
                _ay.Clear();
            }
            if (enter)
            {
                Apply(ui);
                return true;
            }
            if (back) return Leave(ui);
            return false;
        }

        // all the notches at once: the entry is as this frame shows it, so one step n times would ask the same scale n times
        private static void Steps(HudArrangeController c, int steps) => c.ScaleSteps(steps);

        private static bool Inside(UiRect r, float x, float y) => x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height;

        // Enter, A, Apply: saved, and the mode ends
        private void Apply(UiDraw ui)
        {
            if (Controller.Apply())
            {
                UiGameLook.PlaySound(UiSound.Open);
                ui.CloseScreen();
            }
            else
            {
                UiEngine.AddToast(KilnText.T("hudarrange.apply_failed"), ToastKind.Warning, 5);
                ui.CloseScreen();
            }
        }

        // Esc, B, Cancel: nothing unsaved closes at once, else Kiln's confirmation asks (or, where it cannot, the panel does)
        private bool Leave(UiDraw ui)
        {
            if (Controller.Dragging) Controller.PointerUp();
            if (Controller.Back() == HudExit.Close)
            {
                UiGameLook.PlaySound(UiSound.Back);
                ui.CloseScreen();
                return true;
            }
            var req = ConfirmPanel.Ask(Question(), discard =>
            {
                Volatile.Write(ref _confirm, null);
                _asking = false;
                if (discard) _discard = true;
            });
            if (req is not null)
            {
                Volatile.Write(ref _confirm, req);
                _asking = true;
            }
            else _inline = true;  // no surface to ask in: the panel's own question
            return false;
        }

        private bool _discard;

        private static ConfirmQuestion Question() => new(KilnText.T("hudarrange.discard.title"), KilnText.T("hudarrange.discard.body"),
            KilnText.T("hudarrange.discard.keep"), KilnText.T("hudarrange.discard.act"), ConfirmTone.Destructive);

        // ---- drawing over the HUD ----

        private void DrawOverlay(UiDraw ui, UiKit k)
        {
            var c = Controller;
            Underlay?.Invoke(ui);
            var pointer = ui.Pointer;
            var under = pointer is { } p && !Inside(_panel, p.X, p.Y) ? HudGeometry.Pick(c.Entries, p.X, p.Y) : null;
            var s = Math.Max(1f, ui.Height / 1080f);
            foreach (var e in c.Entries)
            {
                if (!e.HasRect) continue;
                var selected = e.Key == c.Selected;
                var hidden = e.Layout.Hidden;
                var changed = c.Draft.IsChanged(e);
                var token = selected ? UiToken.Gold : under is not null && under.Key == e.Key ? UiToken.CaptionGold : hidden ? UiToken.Muted : UiToken.Ink;
                var alpha = selected ? 1f : hidden ? 0.75f : under is not null && under.Key == e.Key ? 0.95f : 0.6f;
                var col = k.TokenColor(token, alpha);
                var r = e.Rect;
                if (selected) ui.DrawRect(UiLayer.Background, r.X, r.Y, r.X + r.Width, r.Y + r.Height, k.TokenColor(UiToken.Gold, 0.12f));
                var thick = (selected ? 3f : 1.5f) * s;
                if (hidden) Dashed(ui, r, col, thick, 8 * s);
                else ui.DrawRect(UiLayer.Background, r.X, r.Y, r.X + r.Width, r.Y + r.Height, col, 0, thick);
                Label(ui, k, e, selected, changed, hidden, s);
            }
            if (c.Guides is { } g)
            {
                var gold = k.TokenColor(UiToken.Ember, 0.95f);
                if (g.GuideX is { } gx) ui.DrawRect(UiLayer.Background, gx - 0.5f * s, 0, gx + 0.5f * s, ui.Height, gold);
                if (g.GuideY is { } gy) ui.DrawRect(UiLayer.Background, 0, gy - 0.5f * s, ui.Width, gy + 0.5f * s, gold);
            }
        }

        // an outline made of dashes (a hidden entry: it is not drawn in play)
        private static void Dashed(UiDraw ui, UiRect r, Color col, float thick, float dash)
        {
            float x0 = r.X, y0 = r.Y, x1 = r.X + r.Width, y1 = r.Y + r.Height;
            for (var x = x0; x < x1; x += dash * 2)
            {
                var e = Math.Min(x + dash, x1);
                ui.DrawRect(UiLayer.Background, x, y0, e, y0 + thick, col);
                ui.DrawRect(UiLayer.Background, x, y1 - thick, e, y1, col);
            }
            for (var y = y0; y < y1; y += dash * 2)
            {
                var e = Math.Min(y + dash, y1);
                ui.DrawRect(UiLayer.Background, x0, y, x0 + thick, e, col);
                ui.DrawRect(UiLayer.Background, x1 - thick, y, x1, e, col);
            }
        }

        // the small label on an outline: the name and, for the selection or a changed entry, a mark; on a plate so it reads on any
        // HUD; above the rectangle, or inside it at the top of the screen
        private static void Label(UiDraw ui, UiKit k, HudEntry e, bool selected, bool changed, bool hidden, float s)
        {
            var text = HudNames.Label(e) + (changed ? " *" : "") + (hidden ? " " + KilnText.T("hudarrange.label_hidden") : "");
            var size = (selected ? 17f : 15f) * s;
            var (tw, th) = ui.MeasureText(text, size);
            var padX = 5 * s;
            var padY = 2 * s;
            var x = e.Rect.X;
            var y = e.Rect.Y - th - 2 * padY;
            if (y < 0) y = e.Rect.Y + 1;
            x = Math.Clamp(x, 0, Math.Max(0, ui.Width - tw - 2 * padX));
            ui.DrawRect(UiLayer.Background, x, y, x + tw + 2 * padX, y + th + 2 * padY, k.TokenColor(UiToken.Panel, 0.9f));
            ui.DrawRect(UiLayer.Background, x, y, x + tw + 2 * padX, y + th + 2 * padY, k.TokenColor(selected ? UiToken.Gold : UiToken.Edge, selected ? 1f : 0.8f), 0, Math.Max(1, s));
            ui.DrawText(UiLayer.Background, x + padX, y + padY, text, k.TokenColor(selected ? UiToken.Gold : hidden ? UiToken.Sub : UiToken.Ink), size);
        }

        // The panel never covers the selection: when it does after the selection changed or a drag ended, it steps to the other side.
        private void Dock(UiDraw ui)
        {
            var c = Controller;
            if (c.Dragging) return;
            var key = c.Selected + (c.SelectedEntry is { } e ? $"@{e.Rect.X:0},{e.Rect.Y:0}" : "");
            if (key == _dockedFor || _screen is null) return;
            _dockedFor = key;
            if (c.SelectedEntry is not { HasRect: true } sel) return;
            if (HudDock.Avoid(_panel, sel.Rect, c.Screen) is { } to)
                _screen.MoveTo(to.X / Math.Max(1, ui.Width), to.Y / Math.Max(1, ui.Height), 0, 0);
        }

        // ---- the panel ----

        private void DrawPanel(UiDraw ui, UiKit k, HudInputs inputs, bool paused)
        {
            var c = Controller;
            var area = k.ContentArea;
            float x0 = area.X, x1 = area.X + area.Width;
            var hintH = k.U(HintRow) * FootRows(ui, area.Width).Length;
            var y = area.Y;
            var bottom = area.Y + area.Height - hintH;

            // the buttons: Apply and Cancel, then Reset selected and Reset all
            var big = k.ButtonHeight();
            var small = k.ButtonHeight(compact: true);
            var resetSel = KilnText.T("hudarrange.reset_selected");
            var resetAll = KilnText.T("hudarrange.reset_all");
            var (rsw, _) = k.ButtonSize(resetSel, compact: true);
            var (raw, _) = k.ButtonSize(resetAll, compact: true);
            // one under the other in a language whose two words are too long for one line
            var stacked = rsw + k.U(12) + raw > x1 - x0;
            var row3 = bottom - small;
            var row2 = stacked ? row3 - k.U(8) - small : row3;
            var row1 = row2 - k.U(10) - big;
            var details = row1 - k.U(14);

            // the list of entries, above the numbers (a line more for the two switches in a language with longer words)
            var switches = Switches(ui, k, x1 - x0);
            var detailH = k.U(320) + (switches.Stack ? k.U(SwitchLine) : 0);
            var listBottom = details - detailH;
            DrawList(ui, k, x0, y, x1, listBottom, paused);
            DrawDetails(ui, k, x0, listBottom + k.U(8), x1, switches, paused);

            var apply = KilnText.T("hudarrange.apply");
            var cancel = KilnText.T("hudarrange.cancel");
            var (aw, _) = k.ButtonSize(apply);
            if (k.ButtonAt(x0, row1, apply + "##kiln.hudarrange.apply", UiButtonKind.Primary, new UiWidgetOptions { Disabled = paused }) && !paused) Apply(ui);
            if (k.ButtonAt(x0 + aw + k.U(12), row1, cancel + "##kiln.hudarrange.cancel", UiButtonKind.Secondary, new UiWidgetOptions { Disabled = paused }) && !paused)
                Leave(ui);
            if (k.ButtonAt(x0, row2, resetSel + "##kiln.hudarrange.resetsel", UiButtonKind.Secondary,
                    new UiWidgetOptions { Compact = true, Disabled = c.SelectedEntry is not { Editable: true } || paused }))
                c.ResetSelected();
            if (k.ButtonAt(stacked ? x0 : x0 + rsw + k.U(12), row3, resetAll + "##kiln.hudarrange.resetall", UiButtonKind.Secondary,
                    new UiWidgetOptions { Compact = true, Disabled = paused }))
                c.ResetAll();

            DrawFoot(ui, k, new UiRect(x0, bottom + k.U(2), x1 - x0, hintH - k.U(2)));
            if (_inline) DrawInline(ui, k, new UiRect(x0, details - detailH, x1 - x0, detailH + k.U(14) + big + small + (row3 - row2)));
        }

        // The list: a caption for each group, each entry with its state or the reason it has no rectangle (greyed).
        private void DrawList(UiDraw ui, UiKit k, float x0, float y, float x1, float bottom, bool paused)
        {
            var listH = bottom - y;
            if (listH < k.U(30)) return;
            var c = Controller;
            var groups = HudList.Groups(c.Entries);
            var rows = new List<(HudGroup? Group, HudEntry? Entry)>();
            var captions = new List<int>();
            foreach (var g in groups)
            {
                captions.Add(rows.Count);
                rows.Add((g, null));
                foreach (var e in g.Entries) rows.Add((null, e));
            }
            _list.SetCaptions(captions);
            _list.Selected = rows.FindIndex(r => r.Entry is { } e && e.Key == c.Selected);
            k.At(x0, y);
            if (!ui.BeginChild("##kiln.hudarrange.rows", x1 - x0, listH, UiChildFlags.NavFlattened,
                    UiWindowFlags.NoBackground | UiWindowFlags.NoScrollbar | UiWindowFlags.NoScrollWithMouse))
            {
                ui.EndChild();
                return;
            }
            if (rows.Count > 0 && _list.Begin(ui, "kiln.hudarrange.list", rows.Count, 66))
            {
                foreach (var i in _list.Visible)
                {
                    if ((uint)i >= (uint)rows.Count) break;
                    var (group, entry) = rows[i];
                    if (group is not null)
                    {
                        ui.ListCaption(HudNames.Of(group), group.Entries.Count.ToString(System.Globalization.CultureInfo.CurrentCulture));
                        continue;
                    }
                    var e = entry!;
                    // a long name (Russian's for Vitals) is smaller before it is cut
                    var room = x1 - x0 - k.U(70);
                    var size = HudFit.Size(k.Measure(HudNames.Of(e), GameTextStyle.UiListName, 24).Width, room, 24, 20);
                    var content = PageHud.RowOf(e, badge: false, k, room, size) with { Height = 60 };
                    var disabled = !e.HasRect || paused;
                    using var type = ui.TokenOverride(Sized(k, GameTextStyle.UiListName, size));
                    if (ui.ListRow("##kiln.hudarrange.r" + e.Key, content, new UiWidgetOptions { Selected = e.Key == c.Selected, Disabled = disabled, Compact = true }) && !disabled)
                        c.Select(e.Key);
                }
                _list.End();
            }
            ui.EndChild();
        }

        private const float SwitchLine = 36;

        // how the two switches stand in the panel's width: with smaller words, or one under the other
        private static (float Size, bool Stack) Switches(UiDraw ui, UiKit k, float width) =>
            HudFit.Switches(ui.MeasureStyledText(KilnText.T("hudarrange.hidden"), GameTextStyle.UiControl).Width,
                ui.MeasureStyledText(KilnText.T("hudarrange.snap"), GameTextStyle.UiControl).Width, width, k.U(1),
                k.Tokens.TypeOf(GameTextStyle.UiControl).Size);

        private static readonly Dictionary<UiTypeToken, UiTokenOverride> Sizes = [];

        // a style at a smaller size, for a widget that takes no size of its own
        private static UiTokenOverride Sized(UiKit k, GameTextStyle style, float size)
        {
            var type = k.Tokens.TypeOf(style) with { Size = size };
            if (Sizes.TryGetValue(type, out var o)) return o;
            if (Sizes.Count >= 64) Sizes.Clear();
            return Sizes[type] = new UiTokenOverride().SetType(style, type);
        }

        // The selection's numbers: its place and scale with steppers, the hide and snap switches, a word for an inner part.
        private void DrawDetails(UiDraw ui, UiKit k, float x0, float y, float x1, (float Size, bool Stack) switches, bool paused)
        {
            var c = Controller;
            var sel = c.SelectedEntry;
            var name = sel is null ? KilnText.T("hudarrange.nothing") : HudNames.Of(sel);
            k.Text(x0, y, k.Fit(name, GameTextStyle.UiListName, 24, x1 - x0), GameTextStyle.UiListName, 24);
            y += k.LineHeight(GameTextStyle.UiListName, 24) + k.U(6);
            var can = sel is { HasRect: true } && !paused;
            var label = k.U(120);
            // position
            var px = sel is { HasRect: true } ? (long)MathF.Round(sel.Rect.X) : 0;
            var py = sel is { HasRect: true } ? (long)MathF.Round(sel.Rect.Y) : 0;
            var maxX = sel is { HasRect: true } ? Math.Max(0, (long)MathF.Floor(c.Screen.Width - sel.Rect.Width)) : 0;
            var maxY = sel is { HasRect: true } ? Math.Max(0, (long)MathF.Floor(c.Screen.Height - sel.Rect.Height)) : 0;
            var step = sel is not null && HudBarItems.IsBar(sel)
                ? Math.Max(1L, (long)MathF.Round(_lease.UnitPixelsOf(sel), MidpointRounding.AwayFromZero))
                : 1L;
            k.Text(x0, y + k.U(8), KilnText.T("hudarrange.x"), GameTextStyle.UiSecondary, 19, UiToken.Sub);
            if (k.Stepper("hudarrange.x", x0 + label, y, ref px, 0, maxX, new UiStepperOptions { Step = step, Compact = true, Disabled = !can, PlateWidth = 96 }) && sel is not null)
                c.MoveSelectionTo(px, sel.Rect.Y);
            y += k.U(44);
            k.Text(x0, y + k.U(8), KilnText.T("hudarrange.y"), GameTextStyle.UiSecondary, 19, UiToken.Sub);
            if (k.Stepper("hudarrange.y", x0 + label, y, ref py, 0, maxY, new UiStepperOptions { Step = step, Compact = true, Disabled = !can, PlateWidth = 96 }) && sel is not null)
                c.MoveSelectionTo(sel.Rect.X, py);
            y += k.U(46);
            // scale, in hundredths
            var canScale = sel is { Resizable: true, HasRect: true } && !paused;
            var pct = sel is null ? 100 : (long)MathF.Round(sel.Layout.Scale * 100);
            k.Text(x0, y + k.U(8), KilnText.T("hudarrange.scale"), GameTextStyle.UiSecondary, 19, UiToken.Sub);
            var text = sel is { Resizable: true } ? "x" + HudEntries.ScaleText(pct / 100f) : KilnText.T("hudpage.val.fixed");
            var lo = sel is null ? 50 : (long)MathF.Round(sel.MinScale * 100);
            var hi = sel is null ? 200 : (long)MathF.Round(sel.MaxScale * 100);
            if (k.Stepper("hudarrange.scale", x0 + label, y, ref pct, lo, hi, new UiStepperOptions { Step = 5, Compact = true, Disabled = !canScale, Text = text, PlateWidth = 96 }))
                c.SetScale(pct / 100f);
            y += k.U(50);
            // the switches
            var hid = sel is { Layout.Hidden: true };
            k.At(x0, y);
            using (ui.PushVar(UiStyleVar.ItemSpacing, k.U(12), k.U(4)))
            using (ui.TokenOverride(Sized(k, GameTextStyle.UiControl, switches.Size)))
            {
                if (ui.Toggle(KilnText.T("hudarrange.hidden") + "##kiln.hudarrange.hidden", ref hid, new UiWidgetOptions { Disabled = sel is not { Editable: true } || HudBarItems.IsBar(sel) || paused, Compact = true }))
                    c.ToggleHidden();
                if (switches.Stack)
                {
                    y += k.U(SwitchLine);
                    k.At(x0, y);
                }
                else ui.SameLine();
                var snap = c.Snap;
                if (ui.Toggle(KilnText.T("hudarrange.snap") + "##kiln.hudarrange.snap", ref snap, new UiWidgetOptions { Compact = true, Disabled = paused })) c.Snap = snap;
            }
            y += k.U(44);
            // a word on an inner part (its own wrapped lines), then the unsaved count under it
            if (c.SelectedIsInner && sel?.Part is { } part && GameHudPartsPlan.ParentOf(part) is { } outer)
                y += k.Paragraph(x0, y, x1 - x0, KilnText.T("hudarrange.inner", ("outer", HudNames.Part(outer))), GameTextStyle.UiSecondary, 17, UiToken.Sub, maxLines: 3, lineGap: 1.2f) + k.U(6);
            else if (sel is not null && HudBarItems.IsBar(sel))
                y += k.Paragraph(x0, y, x1 - x0, KilnText.T("hudarrange.bar_note"), GameTextStyle.UiSecondary, 17, UiToken.Sub, maxLines: 3, lineGap: 1.2f) + k.U(6);
            if (c.ChangedCount > 0)
                k.Text(x0, y, KilnText.Plural("hudarrange.unsaved", c.ChangedCount), GameTextStyle.UiSecondary, 17, UiToken.Warn);
        }

        // the question the panel asks itself where Kiln's confirmation has no surface (never seen: HostsConfirm gives it one)
        private void DrawInline(UiDraw ui, UiKit k, UiRect r)
        {
            k.Rect(r.X, r.Y, r.X + r.Width, r.Y + r.Height, k.TokenColor(UiToken.Panel));
            var y = r.Y + k.U(10);
            k.Text(r.X + k.U(10), y, KilnText.T("hudarrange.discard.title"), GameTextStyle.UiListName, 24);
            y += k.LineHeight(GameTextStyle.UiListName, 24) + k.U(8);
            y += k.Paragraph(r.X + k.U(10), y, r.Width - k.U(20), KilnText.T("hudarrange.discard.body"), GameTextStyle.UiBody, 20, UiToken.Sub, maxLines: 4, lineGap: 1.3f) + k.U(12);
            var keep = KilnText.T("hudarrange.discard.keep");
            var (kw, _) = k.ButtonSize(keep);
            if (k.ButtonAt(r.X + k.U(10), y, keep + "##kiln.hudarrange.keep", UiButtonKind.Secondary, new UiWidgetOptions { DefaultFocus = true })) _inline = false;
            if (k.ButtonAt(r.X + k.U(22) + kw, y, KilnText.T("hudarrange.discard.act") + "##kiln.hudarrange.discard", UiButtonKind.Destructive)) _discard = true;
        }

        // the hint bar's rows for the device used last, each short enough for the panel
        private UiHint[][] FootRows(UiDraw ui, float width)
        {
            var pad = UiWidgets.Input.Device == UiInputDevice.Gamepad;
            if (_hints is null || pad != _hintsPad || _hintsGeneration != KilnText.Generation || MathF.Abs(_hintsWidth - width) > 0.5f)
            {
                (_hintsPad, _hintsGeneration, _hintsWidth) = (pad, KilnText.Generation, width);
                _hints = HudHintRows.Fit(Hints(pad), row => ui.MeasureHintBar(row).Width, width);
            }
            return _hints;
        }

        // the hint bar, in four rows or more: what moves the selection, then what resets or ends the work
        private void DrawFoot(UiDraw ui, UiKit k, UiRect foot)
        {
            if (_asking) return;  // Kiln's question has its own hint bar at the bottom: two bars over each other cannot be read
            var hints = FootRows(ui, foot.Width);
            var row = foot.Height / hints.Length;
            for (var i = 0; i < hints.Length; i++)
            {
                ui.PlaceNextWidget(foot.X, foot.Y + i * row, foot.X + foot.Width, foot.Y + (i + 1) * row);
                ui.HintBar(hints[i]);
            }
        }

        // short rows of two or three hints, so the narrow panel shows every one: move and pick, resize and hide, reset and no snap, end. Arrow keys are
        // caps joined with "+" (the hint bar draws U+2190 to U+2193 as arrow caps only so)
        private static UiHint[][] Hints(bool pad) => pad
            ?
            [
                [new(UiHintAction.Move, KilnText.T("hudarrange.hint.move")), new(UiHintAction.Previous, ""), new(UiHintAction.Next, KilnText.T("hudarrange.hint.pick"))],
                [new(UiHintAction.LeftTrigger, ""), new(UiHintAction.RightTrigger, KilnText.T("hudarrange.hint.scale"))],
                [new(UiHintAction.Alt, KilnText.T("hudarrange.hint.hide")), new(UiHintAction.Search, KilnText.T("hudarrange.hint.reset"))],
                [new(UiHintAction.Confirm, KilnText.T("hudarrange.hint.apply")), new(UiHintAction.Back, KilnText.T("hudarrange.hint.cancel"))],
            ]
            :
            [
                [new(UiHintAction.Move, KilnText.T("hudarrange.hint.nudge"), "←+↑+→+↓"), new(UiHintAction.View, KilnText.T("hudarrange.hint.pick"), "Tab")],
                [new(UiHintAction.Scroll, KilnText.T("hudarrange.hint.scale"), "+ -"), new(UiHintAction.Alt, KilnText.T("hudarrange.hint.hide"), "H")],
                [new(UiHintAction.Search, KilnText.T("hudarrange.hint.reset"), "R"), new(UiHintAction.Alt, KilnText.T("hudarrange.hint.nosnap"), "Alt")],
                [new(UiHintAction.Confirm, KilnText.T("hudarrange.hint.apply"), "Enter"), new(UiHintAction.Back, KilnText.T("hudarrange.hint.cancel"), "Esc")],
            ];
    }
}

/// <summary>How the narrow arrange panel fits a language with longer words.</summary>
internal static class HudFit
{
    // native widgets_state.h: kToggleCompactW and kToggleGap; then the panel's own gap between the two switches
    private const float Track = 46 + 6, Gap = 12;
    private const float LeastSwitchText = 18;

    /// <summary>The text size at which words <paramref name="wide"/> pixels wide at <paramref name="full"/> units fit
    /// <paramref name="room"/> pixels: a whole unit, never under <paramref name="least"/>.</summary>
    internal static float Size(float wide, float room, float full, float least) =>
        !(room > 0) || wide <= room ? full : Math.Clamp(MathF.Floor(full * room / wide), Math.Min(least, full), full);

    /// <summary>Two compact switches (Hidden in play, Snap) with words this wide (pixels at <paramref name="full"/> units) in
    /// <paramref name="width"/> pixels at <paramref name="unit"/> pixels a unit: the size of their words, and whether they
    /// need a line each even so (then at the full size).</summary>
    internal static (float Size, bool Stack) Switches(float first, float second, float width, float unit, float full)
    {
        float room = width - (2 * Track + Gap) * unit, words = first + second;
        if (words <= room) return (full, false);
        var size = Size(words, room, full, LeastSwitchText);
        return size > 0 && words * size / full <= room ? (size, false) : (full, true);
    }
}

/// <summary>The arrange panel's hint rows in a language with longer words: a row too wide for the panel is two rows, since the
/// hint bar drops whole hints from a row's start when it is short of room.</summary>
internal static class HudHintRows
{
    /// <summary><paramref name="rows"/>, each one that <paramref name="measure"/> finds wider than <paramref name="width"/>
    /// split in two before its last hint. A hint with no words of its own (the first of a pair of caps) stays with the next.</summary>
    internal static UiHint[][] Fit(UiHint[][] rows, Func<UiHint[], float> measure, float width)
    {
        var fit = new List<UiHint[]>(rows.Length + 2);
        foreach (var row in rows)
        {
            var cut = row.Length - 1;
            while (cut > 0 && row[cut - 1].Label.Length == 0) cut--;
            if (cut > 0 && width > 0 && measure(row) > width)
            {
                fit.Add(row[..cut]);
                fit.Add(row[cut..]);
            }
            else fit.Add(row);
        }
        return [.. fit];
    }
}
