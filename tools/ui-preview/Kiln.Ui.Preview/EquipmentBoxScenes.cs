// SPDX-License-Identifier: MIT
// kiln#408: the boxes for modded equipment slots on the game's Character page, as shell scenes (preview.sh --shell-scene
// equipment-boxes-...; ShellScenes.cs lists them): Kiln's own boxes over sample slots, where they stand in the game. The
// game's page is not drawn: grey blocks stand where a picture of it has its tabs, slots, numbers and box
// (docs/re/game-ui.md "The Character page's layout"), so a picture shows what stands beside what, not the game's look.
namespace Kiln.UiPreview;

internal static unsafe class EquipmentBoxScenes
{
    /// <summary><paramref name="slots"/> sample slots (up to 32) on the Character page. <paramref name="focus"/>: the boxes
    /// have the controller; <paramref name="hover"/>: the pointer rests on the box at this place; <paramref name="german"/>:
    /// Kiln's texts in German; <paramref name="gameUi"/>: the size of the game's own UI (1.25: a quarter larger).</summary>
    public static void Page(PlateRun r, int slots, bool focus = false, int? hover = null, bool german = false, float gameUi = 1) =>
        Page(r, EquipmentScenes.Sample(slots, fits: true), focus, hover, german, gameUi);

    /// <summary>The same with a sheet of its own.</summary>
    public static void Page(PlateRun r, EquipmentSheet sheet, bool focus = false, int? hover = null, bool german = false, float gameUi = 1)
    {
        var (tab, current, texts, look) = (EquipmentPanel.CharacterTab, EquipmentPanel.CurrentScreen, KilnText.Directory, PlayerLook.Current);
        var screen = new GameScreen(GameUiState.Play, HudScreen.Character, ScreenKind.Character, 0, null, 0, 1);
        EquipmentPanel.CharacterTab = static () => (1, 1);  // the game's menu, on its Character tab in this very frame
        EquipmentPanel.CurrentScreen = () => screen;
        Plates.MenuStatus(false);  // over the game's menu, not Kiln's
        Action<UiDraw> page = GamePage;
        Ui.Frame += page;
        r.Owned.Add(new Undo(() =>
        {
            Plates.MenuStatus(true);
            Ui.Frame -= page;
            EquipmentOverlayHost.Shutdown();
            EquipmentBoxes.ResetForTests();
            PlayerStorageMirror.ResetForTests();
            (EquipmentPanel.CharacterTab, EquipmentPanel.CurrentScreen) = (tab, current);
            if (!german) return;
            KilnText.Directory = texts;
            PlayerLook.Use(look);
        }));
        if (german)
        {
            KilnText.Directory = PlatesSettings.RuntimeLocales();
            PlayerLook.Use(look with { Language = "de" });
        }
        EquipmentBoxes.GameScale = () =>
        {
            // Without the game nobody has read its canvas, and then no box is drawn: this scene says it was read.
            var s = UiGameLook.Scale;
            var (w, h) = EquipmentPanel.Canvas(r.W, r.H, s);
            return s with { PixelsPerUnit = s.PixelsPerUnit * gameUi, CanvasWidth = w / gameUi, CanvasHeight = h / gameUi, FromGame = true };
        };
        EquipmentOverlayHost.Install(static () => default);  // the player's Equipment Manager is on
        PlayerStorageMirror.ReceiveSheet(sheet);
        EquipmentBoxes.Tick(screen, true);
        if (focus) EquipmentBoxes.Current?.Focus(true);
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(2);
        if (EquipmentBoxes.Drawn == null) r.Notes.Add("no boxes drawn");
        else if (hover is { } at)
        {
            var box = EquipmentBoxes.Place(r.W, r.H, EquipmentBoxes.GameScale(), sheet.Slots.Length, glider: EquipmentBoxes.Glider(sheet), cloak: EquipmentBoxes.Cloak(sheet))[at].Box;
            Plates.Mouse(box.X + box.W / 2, box.Y + box.H / 2, 0);
            r.Settle(2);
        }
    }

    // In the game's UI units from the canvas middle.
    private static void GamePage(UiDraw ui)
    {
        var (canvasW, canvasH) = EquipmentPanel.Canvas(ui.Width, ui.Height, EquipmentBoxes.GameScale());
        float ux = ui.Width / canvasW, uy = ui.Height / canvasH, midX = ui.Width / 2, midY = ui.Height / 2;
        void Block(float left, float top, float right, float bottom, uint rgba) => ui.DrawRect(UiLayer.Background,
            midX + left * ux, midY + top * uy, midX + right * ux, midY + bottom * uy, Color.FromRgba(rgba), 4 * ux);
        void Slot(float left, float top, string name = "")
        {
            Block(left, top, left + 127, top + 127, 0x80868cff);
            Block(left + 4, top + 4, left + 123, top + 123, 0x30363aff);
            if (name.Length == 0) return;
            var text = EquipmentStyle.Measure(ui, name, 17 * uy);
            EquipmentStyle.Text(ui, UiLayer.Background, midX + (left + 63.5f) * ux - text.Width / 2,
                midY + (top + 63.5f) * uy - text.Height / 2, name, EquipmentStyle.Silver, 17 * uy);
        }
        ui.DrawRect(UiLayer.Background, 0, 0, ui.Width, ui.Height, Color.FromRgba(0x1c2226ff));
        for (var i = -3; i <= 3; i++)  // the menu's tabs
            Block(i * 164 - 66, 18 - canvasH / 2, i * 164 + 66, 58 - canvasH / 2, 0x4a5258ff);
        for (var row = 0; row < 5; row++)
        {
            var y = -401 + row * 172;
            Slot(-428, y, row == 3 ? "Glider" : "");
            Slot(302, y);
            if (row >= 3) Slot(-566, y, row == 3 ? "Grappling Hook" : "");  // tools and rings
            if (row >= 3) continue;
            Block(-616, y + 35, -445, y + 57, 0x5c656bff);  // a stat's name and number
            Block(-520, y + 66, -445, y + 96, 0x8a9298ff);
        }
        Block(456, -401, 590, -345, 0x5c656bff);   // armour
        Block(456, -321, 560, -265, 0x5c656bff);
        Block(-140, -400, 140, 400, 0x262d32ff);   // the character
        Block(434, -242, 889, 418, 0x30383eff);    // level bar, All Attributes, buffs and status
        Block(-125, 415, 121, 439, 0x5c656bff);    // Customize Appearance
        const string note = "Preview only: the grey blocks stand for the game's own page";
        var font = 22 * uy;
        var size = EquipmentStyle.Measure(ui, note, font);
        EquipmentStyle.Text(ui, UiLayer.Background, midX - size.Width / 2, midY + Math.Min(480, canvasH / 2 - 30) * uy, note, EquipmentStyle.Silver, font);
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
