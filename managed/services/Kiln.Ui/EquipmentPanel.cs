// SPDX-License-Identifier: MIT
// The character screen and the character tab of the in-game menu. Both ends of
// a drag belong to Kiln so the game never starts a second inventory transaction.
namespace Kiln;

internal static class EquipmentPanel
{
    // Kiln.Map owns the tab reader and already references Kiln.Ui: whether the tabbed menu's selected tab is Character, null
    // while it cannot say (no tabbed menu read, or no reader).
    internal static Func<bool?>? CharacterTab;
    private static volatile bool _open, _focused;
    private static bool _stick;
    private static int _focusFrames;
    private static string? _selected;
    private static uint _view;

    internal static uint Demand => _open && PlayerStorageMirror.Sheet is { Slots.Length: > 0 } ? 1u : 0u;
    internal static uint Capture => _focused ? Demand : 0;

    // The screens the tabbed menu reports: the game keeps the one its key opened (N: Character, B: Backpack) while the player
    // changes tabs, so the screen alone does not say which tab shows (GitHub kiln#294).
    internal static bool TabbedMenu(HudScreen hud) =>
        hud is HudScreen.InGameMenu or HudScreen.Map or HudScreen.Journal or HudScreen.Character or HudScreen.PlayerCrafting
            or HudScreen.Backpack or HudScreen.SkillTree;

    // The selected tab decides whichever key opened the menu; only when it is not known does the opening screen stand in.
    internal static bool Shows(GameScreen screen, bool? characterTab) =>
        screen.State == GameUiState.Play && !screen.PopupOpen && screen.Crafting == null && TabbedMenu(screen.Hud) &&
        (characterTab ?? screen.Hud == HudScreen.Character);

    internal static void Install()
    {
        if (!UiNative.HasGameUi) return;
        PlayerStorageMirror.SheetChanged = Refresh;
        Ui.Screens.UiTick += Tick;
        Tick(Ui.Screens.Current);
    }

    private static void Refresh()
    {
        if (Demand == 0) _focused = false;
        UiEngine.Recount();
    }

    private static void Tick(GameScreen screen)
    {
        var open = Shows(screen, TabbedMenu(screen.Hud) && PlayerStorageMirror.Sheet is { Slots.Length: > 0 }
            ? CharacterTab?.Invoke() : null);
        if (open == _open) return;
        _open = open;
        Refresh();
    }

    // A drag's kind includes the session and revision. A re-sort or a replacement
    // while the button is down cannot turn it into a drag of the new occupant.
    internal static string DragKind(EquipmentSheet sheet, bool backpack) =>
        $"equipment.{sheet.View}.{sheet.Seq}.{(backpack ? "pack" : "slot")}";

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
        if (!_open || ui.MenuOpen || PlayerStorageMirror.Sheet is not { Slots.Length: > 0 } sheet ||
            !UiWidgets.Available || !ui.HasLayout)
        {
            if (_focused) Focus(false);
            return;
        }
        if (_view != sheet.View)
        {
            _view = sheet.View;
            _selected = null;
        }
        var input = UiWidgets.Input;
        var stick = (input.PadHeld & PadButtons.RightStick) != 0;
        if (stick && !_stick) Focus(!_focused);
        _stick = stick;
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
            if (!_focused) flags |= ImGuiFlags.NoFocusOnAppearing;
            if (_focusFrames == 2) ui.FocusNextWindow();
            var show = ui.BeginWindowNoClose("Equipment###kiln.extra-equipment", flags);
            try
            {
                if (show) Contents(ui, sheet, height, input.PadConnected);
                if (_focused)
                {
                    if (_focusFrames > 0 && --_focusFrames == 0) ui.ShowFocus();
                    if (ui.KeyPressed(UiKey.Escape) || ui.KeyPressed(UiKey.GamepadB, claim: true) ||
                        (ui.ButtonHeld() && ui.Pointer is { } at && !Ui.Crafting.Inside(ui.WindowRect, at.X, at.Y))) Focus(false);
                }
            }
            finally { ui.EndWindow(); }
        }
        finally { ui.RestoreLooks(depth); }
    }

    private static void Focus(bool take)
    {
        _focused = take;
        _focusFrames = take ? 2 : 0;
        UiEngine.Recount();
    }

    private static string ItemText(ItemId item, int count, int level) =>
        Items.DisplayName(Items.ShownAs(item)) + (level > 0 ? $" · Lv {level}" : "") + (count > 1 ? $" ×{count}" : "");

    private static void Contents(UiDraw ui, EquipmentSheet sheet, float height, bool pad)
    {
        var pack = DragKind(sheet, true);
        var slot = DragKind(sheet, false);
        void Pick(int i, int choice)
        {
            if (sheet.Allows(i, choice)) PlayerStorageMirror.PickEquipment(sheet, i, choice);
        }

        if (pad) ui.TextDisabled(_focused ? "D-pad   Move     A   Select     B   Back" : "Press right stick to focus");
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
                    s.FullId == _selected ? Color.Yellow : empty ? Color.Gray : null);
                var right = ui.ItemClicked(UiMouseButton.Right);
                if (empty)
                {
                    if (int.TryParse(ui.DropTarget(pack), out var choice)) Pick(i, choice);
                    if (hit || right) _selected = s.FullId;
                }
                else
                {
                    ui.DragSource(slot, i.ToString(), name);
                    if (hit || right) Pick(i, -1);
                }
                ui.Tooltip($"{s.DisplayName} · {name}\n{s.FullId}");
                ui.SameLine();
                ui.TextWrapped($"{s.DisplayName}\n{name}");
            }
        }
        ui.EndChild();
        ui.Separator("Backpack");
        var back = Array.FindIndex(sheet.Slots, s => !s.Item.IsNone && s.FullId == _selected);
        if (back < 0) back = Array.FindIndex(sheet.Slots, s => !s.Item.IsNone);
        if (ui.Button("Return to backpack", -1) && back >= 0) Pick(back, -1);
        if (int.TryParse(ui.DropTarget(slot), out var source)) Pick(source, -1);
        ui.Tooltip(back < 0 ? "Drop equipment here" : $"Drop equipment here or click to return {sheet.Slots[back].DisplayName}");
        if (ui.BeginChild("equipment.pack", 0, 0, UiChildFlags.NavFlattened))
        {
            if (sheet.Pack.Length == 0) ui.TextDisabled("No matching items");
            for (var j = 0; j < sheet.Pack.Length; j++)
            {
                var p = sheet.Pack[j];
                var to = Destination(sheet, j, _selected);
                var name = ItemText(p.Item, p.Count, p.Level);
                var hit = ui.ItemSlotTile($"{pack}.{j}", Ui.ItemImageAsShown(p.Item));
                var right = ui.ItemClicked(UiMouseButton.Right);
                if (int.TryParse(ui.DropTarget(slot), out var from)) Pick(from, -1);
                ui.DragSource(pack, j.ToString(), name);
                ui.Tooltip(to == -1 ? $"{name}\nUnequip first" : $"{name}\nEquip in {sheet.Slots[to].DisplayName}");
                if (hit || right) Pick(to, j);
                ui.SameLine();
                ui.TextWrapped(name);
            }
        }
        ui.EndChild();
    }
}
