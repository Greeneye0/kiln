// SPDX-License-Identifier: MIT
// The Character tab of the shared in-game menu, regardless of which menu key opened it.
// Both ends of a drag belong to Kiln so the game never starts a second inventory transaction.
namespace Kiln;

internal static class EquipmentPanel
{
    // Kiln.Map owns the tab reader and already references Kiln.Ui. Default means
    // no confirmed Character tab. A new menu has a new generation.
    internal enum MenuCheck { Closed, InFlight, Confirmed }

    internal static Func<(ulong Generation, ulong Frame)>? CharacterTab;
    internal static Func<GameScreen> CurrentScreen = static () => Ui.Screens.Current;
    private static Visit? _current;
    private static long _visits;

    // The UI tick and the render callback can run on different threads. A visit owns
    // one menu generation and storage view, retiring focus, selection and drags when
    // the player leaves Character, the menu reopens, or the sheet empties/changes view.
    internal sealed class Visit(uint view, ulong generation)
    {
        internal readonly uint View = view;
        internal readonly ulong Generation = generation;
        private readonly long _id = Interlocked.Increment(ref _visits);
        private bool _stick, _neutral, _mouseWas;
        internal bool Armed { get; private set; }
        internal volatile bool Focused;
        internal int FocusFrames;
        internal string? Selected;

        internal string DragKind(EquipmentSheet sheet, bool backpack) =>
            $"equipment.{_id}.{sheet.View}.{sheet.Seq}.{(backpack ? "pack" : "slot")}";

        internal bool Input(PadButtons pad, bool mouseDown, bool confirmed = true)
        {
            var mousePressed = mouseDown && !_mouseWas;
            _mouseWas = mouseDown;
            var stick = (pad & PadButtons.RightStick) != 0;
            if (!confirmed)
            {
                if (!stick) _stick = false;
                return mousePressed;
            }
            // Ignore a press carried across tabs and its release frame.
            if (!_neutral)
            {
                _neutral = !mouseDown && (pad & (PadButtons.RightStick | PadButtons.A)) == 0;
                return false;
            }
            Armed = true;
            if (stick && !_stick) Focus(!Focused);
            _stick = stick;
            return mousePressed;
        }

        internal void Focus(bool take)
        {
            if (take && !ReferenceEquals(this, Current)) return;
            Focused = take;
            FocusFrames = take ? 2 : 0;
            UiEngine.Recount();
        }
    }

    internal static Visit? Current => Volatile.Read(ref _current);
    private static EquipmentSheet? ValidSheet(Visit visit) =>
        PlayerStorageMirror.Sheet is { Slots.Length: > 0 } s && s.View == visit.View ? s : null;
    internal static uint Demand => Current is { } v && ValidSheet(v) != null ? 1u : 0u;
    internal static uint Capture => Current is { Focused: true } v && ValidSheet(v) != null ? 1u : 0u;
    private static bool SharedMenu(GameScreen screen) =>
        screen.State == GameUiState.Play && !screen.PopupOpen && screen.Crafting == null &&
        screen.Hud is HudScreen.InGameMenu or HudScreen.Map or HudScreen.Journal or HudScreen.Character
            or HudScreen.PlayerCrafting or HudScreen.Backpack or HudScreen.SkillTree or HudScreen.Social;

    internal static void Install()
    {
        if (!UiNative.HasGameUi) return;
        PlayerStorageMirror.SheetChanged = SheetChanged;
        Ui.Screens.UiTick += OnTick;
        OnTick(CurrentScreen());
    }

    private static void Close(Visit? visit)
    {
        if (visit != null && Interlocked.CompareExchange(ref _current, null, visit) == visit)
            UiEngine.Recount();
    }

    internal static void SheetChanged()
    {
        var visit = Current;
        if (visit != null && ValidSheet(visit) == null) Close(visit);
    }

    private static (ulong Generation, ulong Frame) ReadMenu()
    {
        try { return CharacterTab?.Invoke() ?? default; }
        catch { return default; }
    }

    private static ulong TickMenu(GameScreen screen)
    {
        if (!SharedMenu(screen) || screen.Frame == 0) return 0;
        var menu = ReadMenu();
        if (menu.Generation == 0 || menu.Frame == 0) return 0;
        return menu.Frame == screen.Frame || menu.Frame == screen.Frame - 1 ? menu.Generation : 0;
    }

    private static unsafe void OnTick(GameScreen screen) =>
        Tick(screen, SharedMenu(screen) && PlayerStorageMirror.Sheet is { Slots.Length: > 0 } &&
            UiWidgets.Available && UiNative.T3 != null && !Ui.MenuOpen);

    internal static void Tick(GameScreen screen, bool available = true)
    {
        var visit = Current;
        var sheet = PlayerStorageMirror.Sheet;
        var generation = available && sheet is { Slots.Length: > 0 } ? TickMenu(screen) : 0;
        if (generation == 0 || sheet == null)
        {
            Close(visit);
            return;
        }
        if (visit?.Generation == generation && visit.View == sheet.View) return;
        var next = new Visit(sheet.View, generation);
        Interlocked.Exchange(ref _current, next);
        if (ValidSheet(next) == null) Close(next);
        else UiEngine.Recount();
    }

    internal static MenuCheck Check(Visit visit, GameScreen screen, bool available, out EquipmentSheet? sheet)
    {
        sheet = null;
        if (!ReferenceEquals(visit, Current)) return MenuCheck.Closed;
        var live = ValidSheet(visit);
        if (!available || live == null || !SharedMenu(screen) || screen.Frame == 0)
        {
            Close(visit);
            return MenuCheck.Closed;
        }
        var menu = ReadMenu();
        if (menu.Generation != visit.Generation || menu.Frame == 0)
        {
            Close(visit);
            return MenuCheck.Closed;
        }
        if (menu.Frame == screen.Frame)
        {
            if (!ReferenceEquals(visit, Current)) return MenuCheck.Closed;
            sheet = live;
            return MenuCheck.Confirmed;
        }
        if (menu.Frame == screen.Frame - 1)
        {
            if (!ReferenceEquals(visit, Current)) return MenuCheck.Closed;
            sheet = live;
            return MenuCheck.InFlight;
        }
        Close(visit);
        return MenuCheck.Closed;
    }

    internal static MenuCheck CheckLive(Visit visit, bool available, out EquipmentSheet? sheet)
    {
        sheet = null;
        if (!ReferenceEquals(visit, Current)) return MenuCheck.Closed;
        var live = ValidSheet(visit);
        var screen = CurrentScreen();
        if (!available || live == null || !SharedMenu(screen) || screen.Frame == 0)
        {
            Close(visit);
            return MenuCheck.Closed;
        }
        var menu = ReadMenu();
        if (menu.Generation == visit.Generation && menu.Frame > screen.Frame)
        {
            // A UI frame finished between reading screen and map state; refresh screen so
            // its HUD, popup and crafting fields are at least as new as menu.Frame.
            screen = CurrentScreen();
            if (!SharedMenu(screen) || screen.Frame == 0)
            {
                Close(visit);
                return MenuCheck.Closed;
            }
        }
        if (menu.Generation == visit.Generation && menu.Frame == screen.Frame - 1)
        {
            // Priority 0 published screen.Frame ahead of priority 90; retry once in case
            // map publication just completed.
            menu = ReadMenu();
            if (menu.Generation == visit.Generation && menu.Frame > screen.Frame)
            {
                screen = CurrentScreen();
                if (!SharedMenu(screen) || screen.Frame == 0)
                {
                    Close(visit);
                    return MenuCheck.Closed;
                }
            }
        }
        if (menu.Generation != visit.Generation || menu.Frame == 0)
        {
            Close(visit);
            return MenuCheck.Closed;
        }
        if (menu.Frame == screen.Frame)
        {
            if (!ReferenceEquals(visit, Current)) return MenuCheck.Closed;
            sheet = live;
            return MenuCheck.Confirmed;
        }
        if (menu.Frame == screen.Frame - 1)
        {
            if (!ReferenceEquals(visit, Current)) return MenuCheck.Closed;
            sheet = live;
            return MenuCheck.InFlight;
        }
        Close(visit);
        return MenuCheck.Closed;
    }

    internal static bool TryPick(Visit visit, EquipmentSheet shown, int slot, int choice, GameScreen screen, bool available) =>
        Check(visit, screen, available, out var live) == MenuCheck.Confirmed &&
        ReferenceEquals(live, shown) && visit.Armed &&
        PlayerStorageMirror.PickEquipment(shown, slot, choice);

    internal static bool TryPickLive(Visit visit, EquipmentSheet shown, int slot, int choice, bool available) =>
        CheckLive(visit, available, out var live) == MenuCheck.Confirmed &&
        ReferenceEquals(live, shown) && visit.Armed &&
        PlayerStorageMirror.PickEquipment(shown, slot, choice);

    private static bool Available(UiDraw ui) => !ui.MenuOpen && !Ui.MenuOpen && UiWidgets.Available && ui.HasLayout;

    internal static int Destination(EquipmentSheet sheet, int choice, string? selected)
    {
        var first = -1;
        for (var i = 0; i < sheet.Slots.Length; i++)
        {
            if (!sheet.Allows(i, choice)) continue;
            if (sheet.Slots[i].FullId == selected) return i;
            if (first < 0) first = i;
        }
        return first;
    }

    // Where the panel stands (kiln#408). The game lays the Character page out in its own UI units: three fixed columns
    // (570, 400, 570) centred on its canvas, the stats box running past the right one, so the right of the screen is taken.
    // Nothing left of the middle reaches further than the stat labels, 616 units out in English
    // (docs/re/game-ui.md "The Character page's layout"). The panel stands at the screen's left edge, in what is left.
    // kiln-game-value: kept: measured on a picture of the page (docs/re/game-ui.md), not in the game's data; only places the panel (kiln#408, reviewed by Main)
    private const float PageLeft = 616, PageRight = 889;  // units from the canvas middle: the labels' and the stats box's outer edges
    private const float ClearOfLabels = PageLeft + 24;    // units left of the middle the panel stays out of
    private const float ClearOfSlots = 567;   // the outer column of slot tiles (tools, rings: no labels beside them)
    private const float BelowLabels = 80;     // the labelled rows end above this far under the canvas middle
    private const float Narrowest = 200;      // a strip narrower than this (in units) is no place for the panel
    private const float LeastWidth = 160;

    internal readonly record struct Box(float X, float Y, float W, float H);

    /// <summary>The panel's window on an overlay of <paramref name="screenW"/> x <paramref name="screenH"/> pixels, its
    /// content at <paramref name="scale"/> pixels per unit (Kiln's size included), with the game's canvas
    /// <paramref name="game"/> (the window's shape at the game's default UI scale until the game's is read).</summary>
    internal static Box Place(float screenW, float screenH, float scale, UiScaleInfo game, int slots)
    {
        var (canvasW, canvasH) = Canvas(screenW, screenH, game);
        float ux = screenW / canvasW, uy = screenH / canvasH;  // overlay pixels per unit of the game's canvas
        var margin = 8 * ux;
        var wanted = 316 * scale;
        var height = Math.Min(screenH * .72f, (334 + 86 * Math.Min(3, slots)) * scale);
        var width = Math.Min(wanted, (canvasW / 2 - ClearOfLabels) * ux - margin);
        if (width >= Math.Min(wanted, Narrowest * ux)) return new(margin, (screenH - height) / 2, width, height);
        // The game draws its UI so large that the strip is gone: under the labelled rows, beside the tool and ring slots,
        // where no button is, lower and narrower (its lists scroll).
        width = Math.Min(wanted, Math.Max((canvasW / 2 - ClearOfSlots - 8) * ux - margin, LeastWidth * ux));
        height = Math.Min(height, Math.Max(screenH - (canvasH / 2 + BelowLabels) * uy - margin, screenH / 4));
        return new(margin, screenH - margin - height, width, height);
    }

    // The game's canvas in its units; the window's shape at the default UI scale until the game's is read.
    private static (float W, float H) Canvas(float screenW, float screenH, UiScaleInfo game)
    {
        if (game.FromGame && game.CanvasWidth > 0 && game.CanvasHeight > 0) return (game.CanvasWidth, game.CanvasHeight);
        var aspect = screenW / screenH / (16f / 9);
        return (1920 * Math.Max(1, aspect), 1080 * Math.Max(1, 1 / aspect));
    }

    /// <summary>The Character page's outer edges in overlay pixels, the stat labels' on the left and the stats box's on the
    /// right, and the narrowest strip beside it that is a place for a panel.</summary>
    internal static (float Left, float Right, float Narrowest) Page(float screenW, float screenH, UiScaleInfo game)
    {
        var ux = screenW / Canvas(screenW, screenH, game).W;
        return (screenW / 2 - PageLeft * ux, screenW / 2 + PageRight * ux, Narrowest * ux);
    }

    /// <summary>Render thread: where the panel stands in this overlay frame (null: not drawn), for the panels beside the
    /// game's slots, which draw after it.</summary>
    internal static Box? Drawn { get; private set; }

    /// <summary>Whether the game's menu shows its Character tab, extra slots or not. The menu and the screen are read apart
    /// while the UI thread goes on, so a frame or two between them is the same menu. False without the tab reader.</summary>
    internal static bool CharacterShown()
    {
        var menu = ReadMenu();
        if (menu.Generation == 0 || menu.Frame == 0) return false;
        var screen = CurrentScreen();
        return SharedMenu(screen) && Math.Abs((long)(screen.Frame - menu.Frame)) <= 2;
    }

    internal static void Draw(UiDraw ui)
    {
        Drawn = null;
        if (Current is not { } visit) return;
        if (!(ui.Width >= 1 && ui.Height >= 1)) return;  // a minimised window: no place to work out, the visit goes on
        var check = CheckLive(visit, Available(ui), out var sheet);
        if (check == MenuCheck.Closed || sheet == null) return;
        var confirmed = check == MenuCheck.Confirmed;
        var input = UiWidgets.Input;
        var mouseDown = ui.ButtonHeld() || ui.ButtonHeld(UiMouseButton.Right);
        var mousePressed = visit.Input(input.PadHeld, mouseDown, confirmed);
        var focused = visit.Focused && ReferenceEquals(visit, Current);
        var depth = ui.LookDepth;
        ui.PushWindowLook(null, UiStyle.Player, null);
        try
        {
            var box = Place(ui.Width, ui.Height, ui.Scale, UiGameLook.Scale, sheet.Slots.Length);
            ui.NextWindowPos(box.X, box.Y, 1);
            ui.NextWindowSize(box.W, box.H, 1);
            Drawn = box;
            var flags = ImGuiFlags.NoResize | ImGuiFlags.NoMove | ImGuiFlags.NoCollapse;
            if (!focused) flags |= ImGuiFlags.NoFocusOnAppearing | ImGuiFlags.NoNav;
            if (focused && visit.FocusFrames == 2) ui.FocusNextWindow();
            var show = ui.BeginWindowNoClose("Equipment###kiln.extra-equipment", flags);
            try
            {
                if (show) Contents(ui, visit, sheet, box.H, input.PadConnected, confirmed);
                if (visit.Focused && ReferenceEquals(visit, Current))
                {
                    if (show && visit.FocusFrames > 0 && --visit.FocusFrames == 0) ui.ShowFocus();
                    var back = ui.KeyPressed(UiKey.Escape) | ui.KeyPressed(UiKey.GamepadB, claim: true) | ui.MouseBackPressed();
                    var clickedOut = mousePressed && ui.Pointer is { } at && !Ui.Crafting.Inside(ui.WindowRect, at.X, at.Y);
                    if ((back && !UiWidgets.HeldBack(ui.FrameNumber)) || clickedOut) visit.Focus(false);
                }
            }
            finally { ui.EndWindow(); }
        }
        finally { ui.RestoreLooks(depth); }
    }

    private static string ItemText(ItemId item, int count, int level) =>
        Items.DisplayName(Items.ShownAs(item)) + (level > 0 ? $" · Lv {level}" : "") + (count > 1 ? $" ×{count}" : "");

    private const string ReturnText = "Return to backpack";

    /// <summary>The return button's label: the short one when the whole text, <paramref name="textWidth"/> pixels wide,
    /// would be cut (a large Kiln size in the strip <see cref="Place"/> leaves; the button's padding is 13 units a side).</summary>
    internal static string ReturnLabel(float textWidth, float avail, float scale) =>
        textWidth + 26 * scale <= avail ? ReturnText : "Return";

    private static void Contents(UiDraw ui, Visit visit, EquipmentSheet sheet, float height, bool pad, bool confirmed)
    {
        var active = visit.Armed && confirmed;
        var pack = visit.DragKind(sheet, true);
        var slot = visit.DragKind(sheet, false);
        if (visit.Selected != null && !Array.Exists(sheet.Slots, s => s.FullId == visit.Selected))
            visit.Selected = null;
        // A tab, popup or sheet can change even after this draw was admitted.
        void Pick(int i, int choice) => TryPickLive(visit, sheet, i, choice, Available(ui));

        // wrapped: the panel is as wide as the screen leaves room for (Place)
        using (ui.PushColor(UiColorSlot.Text, GameColors.Muted))
            ui.TextWrapped(!pad ? "Drag or right-click to equip or return an item."
                : visit.Focused ? "D-pad   Move     A   Select     B   Back" : "Press right stick to focus");
        if (sheet.Result != ItemsStatus.Done) ui.TextWrapped(sheet.Result switch
        {
            ItemsStatus.NoRoom => "No room. Free a slot first.",
            ItemsStatus.SlotChanged => "Inventory changed. Pick again.",
            ItemsStatus.Unavailable => "Equipment changes unavailable.",
            _ => "Cannot move that item right now."
        });
        if (ui.BeginChild("equipment.slots", 0, Math.Min(height * .44f, 94 * ui.Scale * sheet.Slots.Length), UiChildFlags.NavFlattened))
        {
            string? group = null;
            for (var i = 0; i < sheet.Slots.Length; i++)
            {
                var s = sheet.Slots[i];
                if (group != s.Group) ui.Separator(group = s.Group);
                var empty = s.Item.IsNone;
                var name = empty ? "Empty" : ItemText(s.Item, s.Count, s.Level);
                var hit = ui.ItemSlotTile($"{slot}.{s.FullId}", Ui.ItemImageAsShown(empty ? s.Icon : s.Item),
                    s.FullId == visit.Selected ? Color.Yellow : empty ? Color.Gray : null);
                var right = ui.ItemClicked(UiMouseButton.Right);
                if (empty)
                {
                    if (active && int.TryParse(ui.DropTarget(pack), out var choice)) Pick(i, choice);
                    if (active && (hit || right)) visit.Selected = s.FullId;
                }
                else
                {
                    if (active) ui.DragSource(slot, i.ToString(), name);
                    if (active && (hit || right)) Pick(i, -1);
                }
                ui.Tooltip($"{s.DisplayName} · {name}\n{s.FullId}");
                ui.SameLine();
                ui.TextWrapped($"{s.DisplayName}\n{name}");
            }
        }
        ui.EndChild();
        ui.Separator("Backpack");
        var back = Array.FindIndex(sheet.Slots, s => !s.Item.IsNone && s.FullId == visit.Selected);
        if (back < 0) back = Array.FindIndex(sheet.Slots, s => !s.Item.IsNone);
        var label = ReturnLabel(ui.MeasureText(ReturnText, 0, 0).Width, ui.Cursor.AvailWidth, ui.Scale);
        if (ui.Button($"{label}###return.{slot}", -1) && active && back >= 0) Pick(back, -1);
        if (active && int.TryParse(ui.DropTarget(slot), out var source)) Pick(source, -1);
        ui.Tooltip(back < 0 ? "Drop equipment here" : $"Drop equipment here or click to return {sheet.Slots[back].DisplayName}");
        if (ui.BeginChild("equipment.pack", 0, 0, UiChildFlags.NavFlattened))
        {
            if (sheet.Pack.Length == 0) ui.TextDisabled("No matching items");
            for (var j = 0; j < sheet.Pack.Length; j++)
            {
                var p = sheet.Pack[j];
                var to = Destination(sheet, j, visit.Selected);
                var name = ItemText(p.Item, p.Count, p.Level);
                var hit = ui.ItemSlotTile($"{pack}.{j}", Ui.ItemImageAsShown(p.Item));
                var right = ui.ItemClicked(UiMouseButton.Right);
                if (active && int.TryParse(ui.DropTarget(slot), out var from)) Pick(from, -1);
                if (active) ui.DragSource(pack, j.ToString(), name);
                ui.Tooltip(to == -1 ? $"{name}\nUnequip first" : $"{name}\nEquip in {sheet.Slots[to].DisplayName}");
                if (active && (hit || right)) Pick(to, j);
                ui.SameLine();
                ui.TextWrapped(name);
            }
        }
        ui.EndChild();
    }
}
