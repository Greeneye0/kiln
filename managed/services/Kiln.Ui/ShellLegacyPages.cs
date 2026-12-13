// SPDX-License-Identifier: MIT
// Today's Kiln menu pages inside the shell (KilnShell.cs), for every section no page lane has replaced yet (or whose new page
// faulted this session): the old Mods page's three columns (engines, mods, details: with Kiln's settings and the menu entries
// rows in its engines column, each mod's own settings in its details), and the old tabs' contents on a panel:
//   Settings  -> the Look, Kiln's own configs and Graphics (ModManager.cs SettingsColumns, UiGraphics.cs)
//   Keys      -> the Keys tab (UiEngine.KeysTab)
//   Server    -> the server windows (ServerSection) and the Network tab (UiEngine.NetworkTab)
//   Conflicts -> a note (there was no conflicts view before the redesign)
//   Tools     -> the Overlay tab (UiEngine.OverlayTab: diagnostics, the test toast)
//   Commands  -> PR #169's command browser as it was drawn on the old page (CommandBrowser.Draw: three columns on panels)
//   Hud       -> a note (there was no HUD editor before the shell): where the arrange mode's key is
// They keep their own drawing (raw ImGui in the player's look); the shell gives them its rail, keys, back order and hints.
// Render thread only.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface (tokens)

namespace Kiln;

/// <summary>One of today's pages hosted by the shell.</summary>
internal sealed class ShellLegacyPage(ShellSection section, Action<UiDraw, ShellPageContext> draw, Action<ShellHintList>? hints = null,
    Func<ulong, bool>? typing = null) : IKilnPage
{
    private bool _failedSaid;

    public ShellSection Section => section;

    public int Badge => 0;

    public void Draw(UiDraw ui, ShellPageContext ctx)
    {
        Hold(ui, ctx);
        try
        {
            draw(ui, ctx);
        }
        catch (Exception e)
        {
            if (_failedSaid) return;
            _failedSaid = true;
            UiEngine.Log(LogLevel.Error, $"the Kiln menu's {section} section threw: {e}");
        }
        Hold(ui, ctx);  // a "press a key" armed by this frame's click holds them from this frame on
    }

    // The page's text field, or a "press a key" (the Keys tab's rebind, a mod's shortcut box): Escape, B, Q / E and LB / RB are
    // theirs, not the shell's (kiln.ui puts the Escape that cancels a capture into ImGui's keys too).
    private void Hold(UiDraw ui, ShellPageContext ctx)
    {
        if (UiEngine.WaitsForKey || typing?.Invoke(ui.FrameNumber) == true) ctx.HoldKeys();
    }

    public bool Back(ShellPageContext ctx) => false;  // today's pages have no layers of their own the shell could unwind

    public void Hints(ShellHintList list, ShellPageContext ctx) => hints?.Invoke(list);

    public bool Open(string target, ShellPageContext ctx) => false;
}

/// <summary>The shell's fallback pages, one per section.</summary>
internal static class ShellLegacyPages
{
    private static readonly ShellLegacyPage[] Pages =
    [
        new(ShellSection.Mods, DrawMods, h => h.Add(ShellHintAction.Search, KilnText.T("shell.hints.search")).Add(ShellHintAction.Scroll, KilnText.T("shell.hints.scroll")),
            f => ModManagerHost.Page.Typing(f)),
        new(ShellSection.Settings, (ui, ctx) => Panel(ui, ctx, "kiln.shell.legacy.settings", u => DrawSettings(u, ctx.Scale))),
        new(ShellSection.Keys, (ui, ctx) => Panel(ui, ctx, "kiln.shell.legacy.keys", UiEngine.KeysTab)),
        new(ShellSection.Server, (ui, ctx) => Panel(ui, ctx, "kiln.shell.legacy.server", DrawServer), typing: f => ServerSection.Typing?.Invoke(f) == true),
        new(ShellSection.Conflicts, (ui, ctx) => Panel(ui, ctx, "kiln.shell.legacy.conflicts", u => u.TextWrapped(KilnText.T("shell.legacy.conflicts")))),
        new(ShellSection.Tools, (ui, ctx) => Panel(ui, ctx, "kiln.shell.legacy.tools", UiEngine.OverlayTab)),
        new(ShellSection.Commands, (ui, ctx) => CommandBrowser.Draw(ui, ctx.Content, ctx.Scale, backed: true),
            h => h.Add(ShellHintAction.Search, KilnText.T("shell.hints.search")).Add(ShellHintAction.Scroll, KilnText.T("shell.hints.scroll")),
            CommandBrowser.Typing),
        new(ShellSection.Hud, (ui, ctx) => Panel(ui, ctx, "kiln.shell.legacy.hud", u => u.TextWrapped(KilnText.T("shell.legacy.hud")))),
    ];

    /// <summary>The fallback page of a section.</summary>
    public static IKilnPage For(ShellSection s) => Pages[(int)s];

    // The old Mods section's columns, each on a panel (Backed), at the shell's scale. The shroudlink menus the old page
    // showed in their place have their button on the Server page here (DrawServer): never here, where nothing leads back.
    private static void DrawMods(UiDraw ui, ShellPageContext ctx)
    {
        var page = ModManagerHost.Page;
        page.Backed = true;
        ShroudlinkMenu.Open = false;
        page.DrawSection(ui, ctx.Content, ctx.Scale, ModManagerSection.Mods);
    }

    private static void DrawSettings(UiDraw ui, float s)
    {
        LookPage.Draw(ui, s, (u, text, _) => u.Separator(text));  // the shell's scale, as the old page gave it its own
        ConfigScreens.Draw(ui, "kiln");
        ui.Separator(KilnText.T("menu.sections.graphics"));
        GraphicsPage.Draw(ui);
    }

    private static void DrawServer(UiDraw ui)
    {
        // the server-advertised shroudlink menus: the old Mods page had their button in its tab row, which the shell has not
        if (ShroudlinkMenu.Available || ShroudlinkMenu.Open)  // an open page keeps its way back when the bridge goes
        {
            if (ui.SmallButton(ShroudlinkMenu.Open ? KilnText.T("menu.shroudlink.back") : KilnText.T("menu.shroudlink.open")))
                ShroudlinkMenu.Open = !ShroudlinkMenu.Open;
            if (ShroudlinkMenu.Open)
            {
                ShroudlinkMenu.Draw(ui);
                return;
            }
        }
        (ServerSection.Draw ?? ServerSection.Empty)(ui);
        ui.Separator(KilnText.T("menu.sections.network"));
        UiEngine.NetworkTab(ui);
    }

    // An opaque reading surface over the work area, the old tab's content inside with the design's padding.
    private static void Panel(UiDraw ui, ShellPageContext ctx, string id, Action<UiDraw> draw)
    {
        var t = KilnShell.TokensNow;
        var r = ctx.Content;
        var s = ctx.Scale;
        ui.DrawRect(UiLayer.Window, r.X, r.Y, r.Right, r.Bottom, t[UiToken.Panel]);
        ui.DrawRect(UiLayer.Window, r.X, r.Y, r.Right, r.Bottom, t[UiToken.Edge], 0, 1 * s);
        var pad = t.Metric(UiMetric.PanelPadding) * s;
        var c = ui.Cursor;
        ui.SetCursor(r.X - c.WindowX, r.Y - c.WindowY);
        using (ui.PushColor(UiColorSlot.ChildBg, Color.Black.WithAlpha(0)))
        using (ui.PushVar(UiStyleVar.WindowPadding, pad, pad))
        {
            try
            {
                if (ui.BeginChild(id, r.Width, r.Height, UiChildFlags.NavFlattened | UiChildFlags.Padding))
                {
                    using (ui.FontSize(17 * s / (ui.Scale > 0 ? ui.Scale : 1))) draw(ui);
                }
            }
            finally
            {
                ui.EndChild();  // also when the old tab threw (ShellLegacyPage logs it): the shell's window stays whole
            }
        }
    }
}
