// SPDX-License-Identifier: MIT
// The character screen and the character tab of the in-game menu. Both ends of
// a drag belong to Kiln so the game never starts a second inventory transaction.
namespace Kiln;

internal static class EquipmentPanel
{
    // Kiln.Map owns the tab reader and already references Kiln.Ui. Zero means
    // no confirmed Character tab. A new menu has a new generation.
    internal static Func<ulong, bool, ulong>? CharacterTab;
    private static Visit? _current;
    private static long _visits;

    // The UI tick and the render callback can run on different threads. Retire
    // all render state together, including focus requests and unfinished drags.
    internal sealed class Visit(EquipmentSheet sheet, ulong generation)
    {
        internal readonly EquipmentSheet Sheet = sheet;
        internal readonly ulong Generation = generation;
        private readonly long _id = Interlocked.Increment(ref _visits);
        private bool _stick, _neutral;
        internal bool Armed { get; private set; }
        internal volatile bool Focused;
        internal int FocusFrames;
        internal string? Selected;

        internal string DragKind(bool backpack) =>
            $"equipment.{_id}.{Sheet.View}.{Sheet.Seq}.{(backpack ? "pack" : "slot")}";

        internal void Input(PadButtons pad, bool mouseDown)
        {
            // Ignore a press carried across tabs and its release frame.
            if (!_neutral)
            {
                _neutral = !mouseDown && (pad & (PadButtons.RightStick | PadButtons.A)) == 0;
                return;
            }
            Armed = true;
            var stick = (pad & PadButtons.RightStick) != 0;
            if (stick && !_stick) Focus(!Focused);
            _stick = stick;
        }

        internal void Focus(bool take)
        {
            Focused = take;
            FocusFrames = take ? 2 : 0;
            UiEngine.Recount();
        }
    }

    internal static Visit? Current => Volatile.Read(ref _current);
    internal static uint Demand => Current is { } v && ReferenceEquals(PlayerStorageMirror.Sheet, v.Sheet) ? 1u : 0u;
    internal static uint Capture => Current is { Focused: true } v && ReferenceEquals(PlayerStorageMirror.Sheet, v.Sheet) ? 1u : 0u;
    private static bool SharedMenu(GameScreen screen) =>
        screen.State == GameUiState.Play && !screen.PopupOpen && screen.Crafting == null &&
        screen.Hud is HudScreen.InGameMenu or HudScreen.Map or HudScreen.Journal or HudScreen.Character
            or HudScreen.PlayerCrafting or HudScreen.Backpack or HudScreen.SkillTree or HudScreen.Social;

    internal static void Install()
    {
        if (!UiNative.HasGameUi) return;
        PlayerStorageMirror.SheetChanged = SheetChanged;
        Ui.Screens.UiTick += OnTick;
        OnTick(Ui.Screens.Current);
    }

    private static void Close(Visit? visit)
    {
        if (visit != null && Interlocked.CompareExchange(ref _current, null, visit) == visit)
            UiEngine.Recount();
    }

    internal static void SheetChanged()
    {
        var visit = Current;
        if (!ReferenceEquals(visit?.Sheet, PlayerStorageMirror.Sheet)) Close(visit);
    }

    private static ulong Menu(GameScreen screen, bool tick)
    {
        if (!SharedMenu(screen)) return 0;
        try { return CharacterTab?.Invoke(screen.Frame, tick) ?? 0; }
        catch { return 0; }
    }

    private static unsafe void OnTick(GameScreen screen) =>
        Tick(screen, SharedMenu(screen) && PlayerStorageMirror.Sheet is { Slots.Length: > 0 } &&
            UiWidgets.Available && UiNative.T3 != null && !Ui.MenuOpen);

    internal static void Tick(GameScreen screen, bool available = true)
    {
        var visit = Current;
        var sheet = PlayerStorageMirror.Sheet;
        var generation = available && sheet is { Slots.Length: > 0 } ? Menu(screen, tick: true) : 0;
        if (generation == 0 || sheet == null)
        {
            Close(visit);
            return;
        }
        if (visit?.Generation == generation && ReferenceEquals(visit.Sheet, sheet)) return;
        var next = new Visit(sheet, generation);
        Interlocked.Exchange(ref _current, next);
        if (!ReferenceEquals(sheet, PlayerStorageMirror.Sheet)) Close(next);
        else UiEngine.Recount();
    }

    internal static bool Ready(Visit visit, GameScreen screen, bool available)
    {
        if (!ReferenceEquals(visit, Current)) return false;
        if (available && ReferenceEquals(visit.Sheet, PlayerStorageMirror.Sheet) &&
            Menu(screen, tick: false) == visit.Generation && ReferenceEquals(visit, Current)) return true;
        Close(visit);
        return false;
    }

    internal static bool TryPick(Visit visit, int slot, int choice, GameScreen screen, bool available) =>
        Ready(visit, screen, available) && visit.Armed &&
        PlayerStorageMirror.PickEquipment(visit.Sheet, slot, choice);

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

    internal static void Draw(UiDraw ui)
    {
        if (Current is not { } visit || !Ready(visit, Ui.Screens.Current, Available(ui))) return;
        var sheet = visit.Sheet;
        var input = UiWidgets.Input;
        visit.Input(input.PadHeld, ui.ButtonHeld() || ui.ButtonHeld(UiMouseButton.Right));
        var depth = ui.LookDepth;
        ui.PushWindowLook(null, UiStyle.Player, null);
        try
        {
            var scale = ui.Scale;
            var width = Math.Min(316 * scale, ui.Width * .44f);
            var height = Math.Min(ui.Height * .72f, (334 + 86 * Math.Min(3, sheet.Slots.Length)) * scale);
            ui.NextWindowPos(ui.Width - 18 * scale, ui.Height * .5f, 1, 1, .5f);
            ui.NextWindowSize(width, height, 1);
            var flags = ImGuiFlags.NoResize | ImGuiFlags.NoMove | ImGuiFlags.NoCollapse;
            if (!visit.Focused) flags |= ImGuiFlags.NoFocusOnAppearing;
            if (visit.FocusFrames == 2) ui.FocusNextWindow();
            var show = ui.BeginWindowNoClose("Equipment###kiln.extra-equipment", flags);
            try
            {
                if (show) Contents(ui, visit, height, input.PadConnected);
                if (visit.Focused && ReferenceEquals(visit, Current))
                {
                    if (visit.FocusFrames > 0 && --visit.FocusFrames == 0) ui.ShowFocus();
                    if (ui.KeyPressed(UiKey.Escape) || ui.KeyPressed(UiKey.GamepadB, claim: true) ||
                        (ui.ButtonHeld() && ui.Pointer is { } at && !Ui.Crafting.Inside(ui.WindowRect, at.X, at.Y))) visit.Focus(false);
                }
            }
            finally { ui.EndWindow(); }
        }
        finally { ui.RestoreLooks(depth); }
    }

    private static string ItemText(ItemId item, int count, int level) =>
        Items.DisplayName(Items.ShownAs(item)) + (level > 0 ? $" · Lv {level}" : "") + (count > 1 ? $" ×{count}" : "");

    private static void Contents(UiDraw ui, Visit visit, float height, bool pad)
    {
        var sheet = visit.Sheet;
        var pack = visit.DragKind(true);
        var slot = visit.DragKind(false);
        // A tab, popup or sheet can change even after this draw was admitted.
        void Pick(int i, int choice) => TryPick(visit, i, choice, Ui.Screens.Current, Available(ui));

        if (pad) ui.TextDisabled(visit.Focused ? "D-pad   Move     A   Select     B   Back" : "Press right stick to focus");
        else
        {
            using var hint = ui.PushColor(UiColorSlot.Text, GameColors.Muted);
            ui.TextWrapped("Drag or right-click to equip or return an item.");
        }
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
                    if (int.TryParse(ui.DropTarget(pack), out var choice)) Pick(i, choice);
                    if (visit.Armed && (hit || right)) visit.Selected = s.FullId;
                }
                else
                {
                    if (visit.Armed) ui.DragSource(slot, i.ToString(), name);
                    if (hit || right) Pick(i, -1);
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
        if (ui.Button($"Return to backpack##{slot}", -1) && back >= 0) Pick(back, -1);
        if (int.TryParse(ui.DropTarget(slot), out var source)) Pick(source, -1);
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
                if (int.TryParse(ui.DropTarget(slot), out var from)) Pick(from, -1);
                if (visit.Armed) ui.DragSource(pack, j.ToString(), name);
                ui.Tooltip(to == -1 ? $"{name}\nUnequip first" : $"{name}\nEquip in {sheet.Slots[to].DisplayName}");
                if (hit || right) Pick(to, j);
                ui.SameLine();
                ui.TextWrapped(name);
            }
        }
        ui.EndChild();
    }
}
