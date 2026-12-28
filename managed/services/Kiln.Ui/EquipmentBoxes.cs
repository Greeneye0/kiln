// SPDX-License-Identifier: MIT
// kiln#408: a box on the game's Character page for each slot a mod registered, while the player's Equipment Manager is on.
// While it is off the panel at the screen's edge (EquipmentPanel) shows the slots, and nothing here runs.
namespace Kiln;

internal static class EquipmentBoxes
{
    /// <summary><see cref="Spot.Slot"/> of the last box when not all slots have one.</summary>
    internal const int More = -1;

    // What the "more" box is selected as: never a slot's full id.
    private const string MoreKey = "";

    // The Character page's own slot grid in the game's UI units from the canvas middle, as the game draws it at 16:9
    // (docs/re/game-ui.md "The Character page's layout"). The boxes stand on that grid, left of the tool and ring slots:
    // column 1 is the first one left of them, rows 3 and 4 are theirs, and above those the stat labels reach 616 units out.
    // The game's own glider is the inner one of the two tool slots (column -1). The cosmetic glider goes beside it, on the free
    // side towards the character: on the other one the grappling hook is between them (HadToRegister's wish). The cloak goes
    // right under that one, beside the rings; further in it would cover the character.
    // kiln-game-value: kept: measured on a picture of the page, not in the game's data; only places Kiln's boxes beside the game's (kiln#408, reviewed)
    private const float Side = 127, ColumnStep = 138, ToolColumn = -566, FirstRow = -401, RowStep = 172,
        ClearOfLabels = 640, UnderTabs = 80, EdgeMargin = 8, ClearOfMiddle = 160;

    private const int LastRow = 4, OwnColumn = -2, GliderRow = 3, CloakRow = 4;
    private const long StatusMs = 4000, OpenMs = 1500;

    private static readonly int[] RowOrder = [3, 4, 2, 1, 0];
    private static readonly Color Clear = new(0, 0, 0, 0);
    private const uint Flags = ImGuiFlags.NoTitleBar | ImGuiFlags.NoResize | ImGuiFlags.NoMove | ImGuiFlags.NoCollapse |
        ImGuiFlags.NoScrollbar | ImGuiFlags.NoScrollWithMouse | ImGuiFlags.NoBackground | ImGuiFlags.NoSavedSettings;

    /// <summary>One box: where it is in the overlay's pixels, the slot it shows (its index in the sheet, or
    /// <see cref="More"/>) and its cell of the page's grid.</summary>
    internal readonly record struct Spot(EquipmentPanel.Box Box, int Slot, int Column, int Row);

    // A box was chosen: the page opens once nothing is held down.
    private sealed record Wish(EquipmentPanel.Visit Visit, string Key, string Slot, bool Pad, long Until);
    // The page opened from a box: what to select again on the way back to the same menu.
    private sealed record Trip(string Key, bool Pad, ulong Generation);

    private static EquipmentPanel.Visit? _current;
    private static readonly Func<EquipmentPanel.Visit, bool> IsCurrent = static v => ReferenceEquals(v, Current);
    // render thread
    private static Wish? _wish;
    private static Trip? _trip;
    private static string? _said;
    private static long _saidUntil, _statusUntil;
    private static ulong? _panelAt;
    private static bool _noRoomSaid;

    /// <summary>The move gate the boxes submit to; null is <see cref="EquipmentMoves"/>' own (tests give their own).</summary>
    internal static EquipmentMoves.Gate? Moves;

    /// <summary>The game's canvas (tests give their own).</summary>
    internal static Func<UiScaleInfo> GameScale = static () => UiGameLook.Scale;

    /// <summary>Milliseconds, for how long a text stays (tests give their own).</summary>
    internal static Func<long> Clock = static () => Environment.TickCount64;

    internal static EquipmentPanel.Visit? Current => Volatile.Read(ref _current);

    /// <summary>Render thread: the rectangle around the boxes of this overlay frame (null: none drawn), for the panels beside
    /// the game's page, which draw after them.</summary>
    internal static EquipmentPanel.Box? Drawn { get; private set; }

    private static EquipmentSheet? ValidSheet(EquipmentPanel.Visit visit) =>
        EquipmentOverlayHost.Installed && PlayerStorageMirror.Sheet is { Slots.Length: > 0 } s && s.View == visit.View ? s : null;

    internal static uint Demand => Current is { } v && ValidSheet(v) != null ? 1u : 0u;
    // None while the page is open over them: it has to be the only one holding input.
    internal static uint Capture =>
        Current is { Focused: true } v && !EquipmentOverlayVisit.Active && ValidSheet(v) != null ? 1u : 0u;

    // Not over a question of the game's, a mod's entity screen or the HUD editor either: a box could be under the pointer there.
    private static bool Eligible(GameScreen screen) => EquipmentOverlayHost.EligibleScreen(screen);

    internal static void Close() => Close(Current);

    private static void Close(EquipmentPanel.Visit? visit)
    {
        if (visit != null && Interlocked.CompareExchange(ref _current, null, visit) == visit)
            UiEngine.Recount();
    }

    internal static void SheetChanged()
    {
        if (Current is { } visit && ValidSheet(visit) == null) Close(visit);
    }

    // From EquipmentPanel's tick while the Equipment Manager is installed.
    internal static void Tick(GameScreen screen, bool available)
    {
        var visit = Current;
        var sheet = PlayerStorageMirror.Sheet;
        var generation = available && sheet is { Slots.Length: > 0 } && Eligible(screen) ? EquipmentPanel.TickMenu(screen) : 0;
        if (generation == 0 || sheet == null)
        {
            Close(visit);
            return;
        }
        if (visit?.Generation == generation && visit.View == sheet.View) return;
        var next = new EquipmentPanel.Visit(sheet.View, generation, IsCurrent);
        Interlocked.Exchange(ref _current, next);
        if (ValidSheet(next) == null) Close(next);
        else UiEngine.Recount();
    }

    /// <summary>A panel docked left of the page in overlay frame <paramref name="frame"/>: from the next one the boxes use
    /// only the two rows beside the tool and ring slots, and the panel stays above them (<see cref="KeepOff"/>).</summary>
    internal static void PanelBeside(ulong frame) => _panelAt = frame;

    /// <summary>A panel left of the page stays off the boxes: capped to the room above them, or put under them where nothing
    /// is left above. Returns its top and the height it may take (0: as tall as it likes). <paramref name="used"/>, the height
    /// taken on that side so far, grows by how far the panel went down: the next one goes under it, not on it.</summary>
    internal static (float Y, float Room) KeepOff(float x, float y, float w, float screenH, float scale, EquipmentPanel.Box boxes,
        ref float used)
    {
        if (x + w <= boxes.X || x >= boxes.X + boxes.W) return (y, 0);
        float gap = 8 * scale, least = 96 * scale;
        var room = boxes.Y - gap - y;
        if (room >= least) return (y, room);
        var top = y;
        y = Math.Max(y, boxes.Y + boxes.H + gap);  // lower still under an earlier panel
        used += y - top;
        return (y, Math.Max(least, screenH - y - gap));
    }

    /// <summary>Whether the measured page can be placed: only on the game's own canvas, and only while that has the
    /// window's shape. Not read (yet), or the last one from before a resize: no boxes rather than boxes in a wrong place.</summary>
    internal static bool Known(float screenW, float screenH, UiScaleInfo game) =>
        game.FromGame && game.CanvasWidth > 0 && game.CanvasHeight > 0 &&
        Math.Abs(screenW * game.CanvasHeight / (screenH * game.CanvasWidth) - 1) < .02f;

    /// <summary>The boxes for <paramref name="slots"/> slots on an overlay of <paramref name="screenW"/> x
    /// <paramref name="screenH"/> pixels with the game's canvas <paramref name="game"/>, in reading order, each the size of
    /// the game's own. As many as fit; then the last one left of the page is <see cref="More"/>. None there where the game
    /// draws its page so large that nothing is free. The slots at the indexes <paramref name="glider"/> and
    /// <paramref name="cloak"/> (-1: none of them) are Kiln's own: the cosmetic glider's always has the place beside the game's
    /// own glider and the cloak's the one under it, and the others stand as if those were not there.</summary>
    internal static Spot[] Place(float screenW, float screenH, UiScaleInfo game, int slots, bool besidePanel = false, int glider = -1,
        int cloak = -1)
    {
        if (slots <= 0 || !(screenW >= 1 && screenH >= 1)) return [];
        bool hasGlider = glider >= 0 && glider < slots, hasCloak = cloak >= 0 && cloak < slots;
        var others = slots - (hasGlider ? 1 : 0) - (hasCloak ? 1 : 0);
        var (canvasW, canvasH) = EquipmentPanel.Canvas(screenW, screenH, game);
        float ux = screenW / canvasW, uy = screenH / canvasH;
        static float Left(int column) => ToolColumn - column * ColumnStep;
        static float Top(int row) => FirstRow + row * RowStep;
        var cells = new List<(int Column, int Row)>();
        void Take(int column, int row)
        {
            if (cells.Count >= others || (besidePanel && row < 3)) return;
            float left = Left(column), top = Top(row);
            if (left < EdgeMargin - canvasW / 2 || top < UnderTabs - canvasH / 2 || top + Side > canvasH / 2 - EdgeMargin) return;
            if (row < 3 && left + Side > -ClearOfLabels) return;
            cells.Add((column, row));
        }
        // Best first: beside the tool and ring slots, then up the column clear of the labels, then further out.
        Take(1, 3);
        Take(2, 3);
        Take(1, 4);
        Take(2, 4);
        Take(2, 2);
        Take(2, 1);
        Take(2, 0);
        for (var column = 3; column <= 16; column++)
            foreach (var row in RowOrder)
                Take(column, row);
        static int ReadingOrder(int rowA, int columnA, int rowB, int columnB) => rowA != rowB ? rowA - rowB : columnB - columnA;
        cells.Sort(static (a, b) => ReadingOrder(a.Row, a.Column, b.Row, b.Column));
        Spot At(int column, int row, int slot) => new(new(screenW / 2 + Left(column) * ux, screenH / 2 + Top(row) * uy,
            Side * ux, Side * uy), slot, column, row);
        var spots = new List<Spot>(cells.Count + 2);
        for (int i = 0, slot = 0; i < cells.Count; i++, slot++)
        {
            while ((hasGlider && slot == glider) || (hasCloak && slot == cloak)) slot++;
            spots.Add(At(cells[i].Column, cells[i].Row, i == cells.Count - 1 && others > cells.Count ? More : slot));
        }
        if (hasGlider) spots.Add(At(OwnColumn, GliderRow, glider));
        if (hasCloak) spots.Add(At(OwnColumn, CloakRow, cloak));
        spots.Sort(static (a, b) => ReadingOrder(a.Row, a.Column, b.Row, b.Column));
        return [.. spots];
    }

    /// <summary>The first slot with no box of its own: where the "more" box opens the page.</summary>
    internal static int FirstHidden(Spot[] spots)
    {
        for (var slot = 0; ; slot++)
        {
            var has = false;
            foreach (var spot in spots) has |= spot.Slot == slot;
            if (!has) return slot;
        }
    }

    /// <summary>The index of the cosmetic glider's slot in the sheet, -1 without one.</summary>
    internal static int Glider(EquipmentSheet sheet) =>
        Array.FindIndex(sheet.Slots, static s => s.FullId == CosmeticGliderSlot.FullId);

    /// <summary>The index of the cloak's slot in the sheet, -1 without one.</summary>
    internal static int Cloak(EquipmentSheet sheet) =>
        Array.FindIndex(sheet.Slots, static s => s.FullId == CloakSlot.FullId);

    private static bool Available(UiDraw ui) => !ui.MenuOpen && !Ui.MenuOpen && UiWidgets.Available && ui.HasLayout;

    internal static void Draw(UiDraw ui)
    {
        Drawn = null;
        if (Current is not { } visit) return;
        if (!(ui.Width >= 1 && ui.Height >= 1)) return;  // a minimised window: the visit goes on
        if (EquipmentOverlayVisit.Active) return;  // the page covers the menu; the visit and what was chosen wait
        var check = EquipmentPanel.LiveMenu(visit.Generation,
            Available(ui) && ValidSheet(visit) != null && Eligible(EquipmentPanel.CurrentScreen()));
        var sheet = ValidSheet(visit);
        if (check == EquipmentPanel.MenuCheck.Closed || sheet == null)
        {
            Close(visit);
            return;
        }
        if (!ReferenceEquals(visit, Current)) return;
        var input = UiWidgets.Input;
        Return(visit, input.Device == UiInputDevice.Gamepad);
        var confirmed = check == EquipmentPanel.MenuCheck.Confirmed;
        var mouseDown = ui.ButtonHeld() || ui.ButtonHeld(UiMouseButton.Right);
        var mousePressed = visit.Input(input.PadHeld, mouseDown, confirmed);
        if (OpenWished(visit, mouseDown || input.PadHeld != 0)) return;

        var game = GameScale();
        if (!Known(ui.Width, ui.Height, game))
        {
            if (visit.Focused) visit.Focus(false);  // nothing to reach
            return;
        }
        var panel = _panelAt is { } at && ui.FrameNumber - at <= 1;
        var spots = Place(ui.Width, ui.Height, game, sheet.Slots.Length, panel, Glider(sheet), Cloak(sheet));
        if (!_noRoomSaid && spots.Length < sheet.Slots.Length && !Array.Exists(spots, static s => s.Slot == More))
        {
            UiEngine.Log(LogLevel.Info, "Equipment boxes: no room on the Character page at this game UI size; " +
                "the Equipment button and its key still open the page");
            _noRoomSaid = true;
        }
        if (spots.Length == 0)
        {
            if (visit.Focused) visit.Focus(false);  // nothing to reach
            return;
        }
        Show(ui, visit, sheet, spots, game, confirmed, mousePressed, input.Device == UiInputDevice.Gamepad);
    }

    // Apart from Draw, which runs in every overlay frame of every player: the lambdas here allocate when the method starts.
    private static void Show(UiDraw ui, EquipmentPanel.Visit visit, EquipmentSheet sheet, Spot[] spots, UiScaleInfo game,
        bool confirmed, bool mousePressed, bool pad)
    {
        var around = Around(spots);
        Drawn = around;
        var focused = visit.Focused && ReferenceEquals(visit, Current);
        // Kiln draws above the game: no box where the game's item tooltip is. All of them while the player is in the boxes.
        var popups = focused ? null : UiNative.ReadPopups();
        var units = (X: ui.Width / game.CanvasWidth, Y: ui.Height / game.CanvasHeight);
        var shown = Array.FindAll(spots, s => !Covered(s.Box, units, popups));
        // The window spans all boxes, and between them are the game's stat labels: it takes the mouse only on a box.
        var pointed = ui.Pointer is { } p && Array.Exists(shown, s =>
            p.X >= s.Box.X && p.X < s.Box.X + s.Box.W && p.Y >= s.Box.Y && p.Y < s.Box.Y + s.Box.H);
        var depth = ui.LookDepth;
        ui.PushWindowLook(null, UiStyle.Player, null);
        try
        {
            using var border = ui.PushVar(UiStyleVar.WindowBorderSize, 0);
            using var spacing = ui.PushVar(UiStyleVar.ItemSpacing, 0, 0);  // each box's hit area is exactly the box
            ui.NextWindowPos(around.X, around.Y, 1);
            ui.NextWindowSize(around.W, around.H, 1);
            var flags = Flags;
            if (!focused) flags |= ImGuiFlags.NoFocusOnAppearing | ImGuiFlags.NoNav;
            if (!pointed) flags |= ImGuiFlags.NoMouseInputs;
            if (focused && visit.FocusFrames == 2) ui.FocusNextWindow();
            bool show;
            using (ui.PushVar(UiStyleVar.WindowPadding, 0, 0))  // for this window only: the boxes' tooltip keeps its margin
                show = ui.BeginWindowNoClose("###kiln.equipment.boxes", flags);
            string? name = null;
            try
            {
                if (show) name = Boxes(ui, visit, sheet, spots, shown, around, confirmed, focused);
                if (visit.Focused && ReferenceEquals(visit, Current))
                {
                    if (show && visit.FocusFrames > 0 && --visit.FocusFrames == 0) ui.ShowFocus();
                    var back = ui.KeyPressed(UiKey.Escape) | ui.KeyPressed(UiKey.GamepadB, claim: true) | ui.MouseBackPressed();
                    if ((back && !UiWidgets.HeldBack(ui.FrameNumber)) || (mousePressed && !pointed)) visit.Focus(false);
                }
            }
            finally { ui.EndWindow(); }
            Line(ui, sheet, around, spots[^1].Row == LastRow, units, popups,
                name ?? (pad && !visit.Focused ? KilnText.T("equipment_manager.reach_slots") : null));
        }
        finally { ui.RestoreLooks(depth); }
    }

    private static bool Covered(EquipmentPanel.Box b, (float X, float Y) units, UiNative.Popups? popups) =>
        UiInventoryBridge.UnderPopup(new UiRect(b.X / units.X, b.Y / units.Y, b.W / units.X, b.H / units.Y), popups);

    // Back from the page to the same menu: the box it was opened from is selected, and the pad is on it again. A player who
    // took the mouse meanwhile gets no focus: it would hold the input from the game.
    private static void Return(EquipmentPanel.Visit visit, bool pad)
    {
        if (_trip is not { } trip) return;
        _trip = null;
        if (trip.Generation != visit.Generation) return;
        visit.Selected = trip.Key;
        if (trip.Pad && pad) visit.Focus(true);
    }

    private static bool OpenWished(EquipmentPanel.Visit visit, bool held)
    {
        if (_wish is not { } wish) return false;
        if (!ReferenceEquals(wish.Visit, visit))
        {
            _wish = null;
            return false;
        }
        var now = Clock();
        if (held)
        {
            _wish = wish with { Until = now + OpenMs };  // the time to open counts from the release
            return false;
        }
        if (now > wish.Until)
        {
            _wish = null;
            (_said, _saidUntil) = (KilnText.T("equipment_manager.cannot_open"), now + 1400);
            return false;
        }
        // The page opens only while nothing else holds the input: let go first, and ask again in a later frame.
        if (visit.Focused)
        {
            visit.Focus(false);
            return false;
        }
        if (!EquipmentOverlay.TryOpenAt(wish.Slot, "slot box")) return false;
        _wish = null;
        _trip = new(wish.Key, wish.Pad, visit.Generation);
        return true;
    }

    // Draws the shown ones of all boxes. Returns the name of the one the pad or the keyboard is on.
    private static string? Boxes(UiDraw ui, EquipmentPanel.Visit visit, EquipmentSheet sheet, Spot[] spots, Spot[] shown,
        EquipmentPanel.Box around, bool confirmed, bool focused)
    {
        var active = visit.Armed && confirmed;
        var names = EquipmentView.SlotNames(sheet.Slots);
        var hidden = sheet.Slots.Length - spots.Length + 1;
        // A slot that went away leaves no box selected; the pad or the keyboard goes to the first one.
        if (visit.Selected is { } was && !Array.Exists(spots, s => Key(sheet, s) == was))
        {
            visit.Selected = null;
            if (focused) visit.FocusFrames = 2;
        }
        using var row = ui.PushColor(UiColorSlot.Header, Clear);
        using var over = ui.PushColor(UiColorSlot.HeaderHovered, Clear);
        using var held = ui.PushColor(UiColorSlot.HeaderActive, Clear);
        using var ring = ui.PushColor(UiColorSlot.NavCursor, Clear);  // the box draws its own focus
        string? focusedName = null;
        foreach (var spot in shown)
        {
            var more = spot.Slot == More;
            var index = more ? FirstHidden(spots) : spot.Slot;  // the "more" box opens the page at the first hidden slot
            var s = sheet.Slots[index];
            var key = Key(sheet, spot);
            var empty = more || s.Item.IsNone;
            ui.SetCursor(spot.Box.X - around.X, spot.Box.Y - around.Y);
            if (focused && visit.FocusFrames > 0 && key == (visit.Selected ?? Key(sheet, spots[0]))) ui.FocusKeyboardHere();
            var hit = ui.Selectable($"###equipment.box.{(more ? "more" : s.FullId)}", false, spot.Box.W, spot.Box.H);
            var item = ui.LastItem;
            var onIt = focused && item.Focused;
            if (onIt && visit.FocusFrames == 0) visit.Selected = key;  // not while the focus is still being placed
            var rect = new UiRect(spot.Box.X, spot.Box.Y, spot.Box.W, spot.Box.H);
            EquipmentArt.Tile(ui, rect, more ? default : empty ? s.Icon : s.Item, !empty, empty,  // shown as by the painter
                visit.Selected == key, item.Hovered, true, empty ? 0 : s.Count, onIt, quiet: true, bare: more);
            var label = more ? KilnText.T("equipment_manager.more_slots", hidden) : names[index];
            var holds = more ? "" : empty ? KilnText.T("equipment_manager.empty") : ItemText(s);
            if (more)
            {
                var count = $"+{hidden}";
                var font = spot.Box.H * .3f;
                var size = EquipmentStyle.Measure(ui, count, font);
                EquipmentStyle.Text(ui, UiLayer.Window, rect.X + (rect.Width - size.Width) / 2,
                    rect.Y + (rect.Height - size.Height) / 2, count, EquipmentStyle.Ivory, font);
            }
            else if (active && !empty && ui.ItemClicked(UiMouseButton.Right)) TakeOff(visit, sheet, index);
            if (item.Hovered)
                ui.Tooltip(more ? label : empty ? $"{label}\n{holds}"
                    : $"{label}\n{holds}\n{KilnText.T("equipment_manager.right_click_to_unequip")}");
            if (onIt) focusedName = more ? label : $"{label} · {holds}";
            if (active && hit)
            {
                visit.Selected = key;
                _wish = new(visit, key, s.FullId, visit.Focused, Clock() + OpenMs);
            }
        }
        return focusedName;
    }

    private static string Key(EquipmentSheet sheet, Spot spot) => spot.Slot == More ? MoreKey : sheet.Slots[spot.Slot].FullId;

    private static string ItemText(ExtraEquipmentSlotView s)
    {
        var name = EquipmentView.PlayerLabel(Items.DisplayName(Items.ShownAs(s.Item)), KilnText.T("equipment_manager.unknown_item"));
        return s.Level > 0 ? $"{name} · {KilnText.T("equipment_manager.level", s.Level)}" : name;
    }

    private static EquipmentPanel.Box Around(Spot[] spots)
    {
        float left = float.MaxValue, top = float.MaxValue, right = 0, bottom = 0;
        foreach (var s in spots)
        {
            left = Math.Min(left, s.Box.X);
            top = Math.Min(top, s.Box.Y);
            right = Math.Max(right, s.Box.X + s.Box.W);
            bottom = Math.Max(bottom, s.Box.Y + s.Box.H);
        }
        return new(left, top, right - left, bottom - top);
    }

    // Through the page's own gate, so with the same server checks as there.
    private static void TakeOff(EquipmentPanel.Visit visit, EquipmentSheet sheet, int slot)
    {
        // Asked again when it is sent, on a host from the server's tick: nothing here may draw.
        bool CanAct() => ReferenceEquals(visit, Current) && visit.Armed && !EquipmentOverlayVisit.Active &&
            ReferenceEquals(PlayerStorageMirror.Sheet, sheet) && ValidSheet(visit) != null &&
            EquipmentPanel.LiveMenu(visit.Generation, Eligible(EquipmentPanel.CurrentScreen())) != EquipmentPanel.MenuCheck.Closed;
        if (Moves is { } gate) gate.Submit(sheet, slot, -1, CanAct);
        else EquipmentMoves.Submit(sheet, slot, -1, CanAct);
        _statusUntil = Clock() + StatusMs;  // say what became of it, a refusal too
    }

    // One line under the boxes: what became of the last click or move, else the name of the box the pad is on or how to
    // reach the boxes with it. Under the game's last slot row it ends before the middle of the page, where the game's own
    // button is; higher up (lastRow false) it stays left of the game's tool and ring slots. With nothing but the cosmetic glider
    // it goes between those two rows, up to the middle too.
    private static void Line(UiDraw ui, EquipmentSheet sheet, EquipmentPanel.Box around, bool lastRow, (float X, float Y) units,
        UiNative.Popups? popups, string? other)
    {
        var now = Clock();
        // The time to read an answer starts when it is here, not while the server still works on it.
        if (now < _statusUntil && (Moves?.Pending(sheet) ?? EquipmentMoves.Pending(sheet))) _statusUntil = now + StatusMs;
        var line = now < _saidUntil ? _said
            : now < _statusUntil ? (Moves?.Status(sheet) ?? EquipmentMoves.Status(sheet)).Message : null;
        if (string.IsNullOrEmpty(line)) line = other;
        if (string.IsNullOrEmpty(line)) return;
        var font = .8f * NavigationHeader.BodyFont(ui);
        float pad = font * .4f, edge = EdgeMargin * units.X, tools = ui.Width / 2 + ToolColumn * units.X;
        var inside = around.X > tools;
        var right = lastRow || inside ? ui.Width / 2 - ClearOfMiddle * units.X : tools - edge;
        var wrap = Math.Max(font * 6, right - (inside ? tools : lastRow ? around.X : edge) - 2 * pad);
        var size = EquipmentStyle.Measure(ui, line, font, wrap);
        var box = new EquipmentPanel.Box(Math.Max(edge, Math.Min(around.X, right - size.Width - 2 * pad)),
            Math.Min(around.Y + around.H + pad, ui.Height - size.Height - 2 * pad), size.Width + 2 * pad, size.Height + pad);
        if (Covered(box, units, popups)) return;
        ui.DrawRect(UiLayer.Foreground, box.X, box.Y, box.X + box.W, box.Y + box.H, EquipmentStyle.Night.WithAlpha(238), 3);
        EquipmentStyle.Text(ui, UiLayer.Foreground, box.X + pad, box.Y + pad / 2, line, EquipmentStyle.Silver, font, wrap: wrap);
    }

    internal static void ResetForTests()
    {
        Volatile.Write(ref _current, null);
        Drawn = null;
        Moves = null;
        GameScale = static () => UiGameLook.Scale;
        Clock = static () => Environment.TickCount64;
        _wish = null;
        _trip = null;
        _said = null;
        _saidUntil = _statusUntil = 0;
        _panelAt = null;
        _noRoomSaid = false;
    }
}
