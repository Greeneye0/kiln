// SPDX-License-Identifier: MIT
// Lane B4's plates (tools/ui-preview/README.md "Plates"): 09 (a mod's window in the game look's frame: kiln.ui.chrome's
// surface, ornamented frame and title row around Kiln.Ui's real Ui.Window) and 10 (toasts, the server notice and a HUD line,
// drawn by Kiln.Ui's real toast and HUD code through kiln.ui.chrome). The window's contents are drawn with the widget set
// (B1's buttons and divider, B2's list rows) as a mod made for mod API 0.2.35 would draw them.
using System.Runtime.CompilerServices;


namespace Kiln.UiPreview;

internal static unsafe class PlatesChrome
{
    [ModuleInitializer]
    internal static void Register()
    {
        PlateScenes.Use("mod-window", "B4", ModWindow);
        PlateScenes.Use("notices", "B4", Notices);
    }

    // ---- plate 09: "Flame Altars", a mod's window in the default chrome ----

    private static void ModWindow(PlateRun r)
    {
        var win = Ui.Window("Mod window", Ledger, new UiWindowOptions
        {
            Width = 828, Height = 577, Position = (0.5f, 538.5f / 1080f), Style = UiStyle.Player, AutoResize = false,
        });
        r.Owned.Add(win);
        if (!ChromeNative.Available) r.NotImplementedAll("kiln.ui.chrome is not served by the preview shim (window drawn as before)");
        if (!UiWidgets.Available) r.NotImplemented("ledger", "kiln.ui.widgets not linked");
        r.Settle();
    }

    private static void Ledger(UiDraw ui)
    {
        var s = ui.Scale;  // the game look's scale here (the window's look)
        var c = ui.Cursor;
        float x = c.ScreenX, y = c.ScreenY, x1 = c.ScreenX + c.AvailWidth;
        var t = UiGameLook.Tokens;
        // the mod's art: a stand-in (the plate shows the mod's own altar picture)
        if (UiGameLook.Art(UiArt.SoftGlow) is { } glow)
            ui.NineSlice(glow, x + 8 * s, y + 4 * s, x + 110 * s, y + 100 * s, t[UiToken.Ember].WithAlpha(0x50),
                options: new UiNineSliceOptions { Stretch = true });
        if (UiGameLook.Art(UiArt.Diamond) is { } diamond)
            ui.NineSlice(diamond, x + 42 * s, y + 30 * s, x + 76 * s, y + 70 * s, t[UiToken.Trim], options: new UiNineSliceOptions { Stretch = true });
        Centered(ui, x + 137 * s, y + 33 * s, "Flame Altars", GameTextStyle.UiScreenTitle, 42);
        Centered(ui, x + 137 * s, y + 75 * s, "Embervale · Altar ledger", GameTextStyle.UiSecondary, 22);
        // the section caption, its rule and the count (B1's divider)
        ui.SetCursor(c.X, c.Y + 106 * s);  // .wintitle (106 tall); the divider's line sits in its own margin
        ui.SectionDivider("Your altars", "3 of 6 built");
        // the columns
        var hy = y + 164 * s;
        ui.StyledText(x + 14 * s, hy, "Altar", GameTextStyle.UiCaption, 14);
        ui.StyledText(x1 - 172 * s, hy, "Level", GameTextStyle.UiCaption, 14, TextAlign.Right);
        ui.StyledText(x1 - 14 * s, hy, "Build radius", GameTextStyle.UiCaption, 14, TextAlign.Right);
        // the rows (B2's list rows), the level in its own column
        (string Name, string Where, string Level, string Radius)[] altars =
            [("Cinderwatch", "Springlands · Pinned", "4", "160 m"), ("Wickerbank", "Revelwood", "3", "120 m"), ("Sunspire", "Nomad Highlands", "2", "80 m")];
        var ry = y + 195 * s;
        const float rowH = 74;
        for (var i = 0; i < altars.Length; i++, ry += rowH * s)
        {
            var a = altars[i];
            ui.PlaceNextWidget(x, ry, x1, ry + rowH * s);
            ui.ListRow("altar" + i, new UiRowContent { Title = a.Name, Subtitle = a.Where, Trailing = a.Radius, Height = rowH },
                new UiWidgetOptions { Selected = i == 0 });
            Centered(ui, x1 - 172 * s, ry + rowH * 0.5f * s, a.Level, GameTextStyle.UiBody, 24, TextAlign.Right);
        }
        // the actions: gold "Unpin altar", stone "Settings" (B1's buttons)
        var by = ry + 25 * s;  // the plate: 140 and 115 units wide, 12 apart, 41 tall, 25 under the ledger
        ui.PlaceNextWidget(x1 - (115 + 12 + 140) * s, by, x1 - (115 + 12) * s, by + 41 * s);
        ui.ActionButton("Unpin altar", UiButtonKind.Primary);
        ui.PlaceNextWidget(x1 - 115 * s, by, x1, by + 41 * s);
        ui.ActionButton("Settings", UiButtonKind.Secondary);
    }

    // text centred on y (StyledText places its top)
    private static void Centered(UiDraw ui, float x, float y, string text, GameTextStyle style, float size, TextAlign align = TextAlign.Left)
    {
        var (_, h) = ui.MeasureStyledText(text, style, size);
        ui.StyledText(x, y - h * 0.5f, text, style, size, align);
    }

    // ---- plate 10: the HUD line, the server notice and four toasts, all in ----

    private static void Notices(PlateRun r)
    {
        UiEngine.ClearToasts();
        r.Owned.Add(new Cleanup());  // later plates see none of these toasts
        var target = Hud.Show("plates.target", "Cinderwatch", HudAnchor.TopLeft);
        target.Value = "84 m";  // the plate's distance in bold; the icon once the game's art is read (below)
        r.Owned.Add(target);
        UiEngine.AddToast("Embervale will restart in ten minutes.", ToastKind.Info, 60, HudAnchor.TopCenter);  // a server notice
        Hud.Toast("Server settings received\nEmbervale has synced its world rules.", ToastKind.Info, 60);
        Hud.Toast("Altar pinned\nCinderwatch is marked on your compass.", ToastKind.Success, 60);
        Hud.Toast("Restart needed\nThe new tracking radius applies next launch.", ToastKind.Warning, 60);
        Hud.Toast("Workshop Orders could not load\nInstall Workshop Library in the launcher.", ToastKind.Error, 60);
        if (!ChromeNative.Available) r.NotImplementedAll("kiln.ui.chrome is not served by the preview shim (today's toasts drawn)");
        r.Settle();
        // the plate's icon: the game's flame altar (icons.baseInfo.iconFlameAltar), Kiln's game art as a kiln.ui image
        var sw0 = System.Diagnostics.Stopwatch.StartNew();
        while (UiGameLook.ArtAt(AltarIcon) is not { State: UiArtState.Ready } && sw0.ElapsedMilliseconds < 5000)
        {
            r.Frame();
            Thread.Sleep(10);
        }
        if (UiGameLook.ArtAt(AltarIcon) is { State: UiArtState.Ready } art)
            target.Icon = art.Image;  // Kiln's game art as an image (UiGameArt.Image), as a mod sets it
        else r.Notes.Add("the HUD line's icon (" + AltarIcon + ") was not read: drawn without it");
        // the toasts enter one after another (the design's stagger): frames until the last one is in
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2500)
        {
            r.Frame();
            Thread.Sleep(30);
        }
        r.Frame();
    }

    private const string AltarIcon = "icons.baseInfo.iconFlameAltar";

    private sealed class Cleanup : IDisposable
    {
        public void Dispose() => UiEngine.ClearToasts();
    }
}
