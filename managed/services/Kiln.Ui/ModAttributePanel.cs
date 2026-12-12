// SPDX-License-Identifier: MIT
// Mods' own attributes beside the game's character screen (since 0.2.0-dev.32.37): the game's Attributes screen draws a
// fixed set of rows from a fixed struct (NetworkPlayerAttributes), so a Kiln client shows the local player's mod attributes
// in a Kiln panel docked beside the backpack/character slots (Ui.Inventory.AddPanel), in the game's look: one row per
// shown attribute, its name on the left and its value as its format shows it on the right, its mod and description on
// hover. Only while at least one mod attribute is shown; nothing at all otherwise.
namespace Kiln;

internal static class ModAttributePanel
{
    private static IDisposable? _panel;
    private static readonly object Lock = new();

    /// <summary>The panel's title.</summary>
    internal const string Title = "Attributes (mods)";

    internal static void Install()
    {
        lock (Lock)
        {
            if (_panel is not null) return;
            try
            {
                if (!Client.Available || !Client.IsClient) return;
                _panel = AddPanel();
            }
            catch (Exception e)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"mod attributes: the panel beside the character screen is off: {e.Message}");
            }
        }
    }

    internal static IDisposable AddPanel() => Ui.Inventory.AddPanel(Title, Draw, new InventoryPanelOptions
    {
        Screens = InventoryScreens.Backpack,
        Width = 260,
        When = static _ => AnyShown(),
    });

    private static bool AnyShown()
    {
        foreach (var a in Attributes.Mods)
            if (a.Shown) return true;
        return false;
    }

    /// <summary>The rows the panel draws for <paramref name="player"/>: (name, value, hover text), in definition order.</summary>
    internal static List<(string Name, string Value, string Hover)> Rows(EntityId player)
    {
        var rows = new List<(string, string, string)>();
        foreach (var a in Attributes.Mods)
            if (a.Shown) rows.Add((a.DisplayName, a.DisplayValue(a.Get(player)), Hover(a)));
        return rows;
    }

    // the hover text is built only for the row under the mouse
    private static string Hover(ModAttribute a) => a.Description is { Length: > 0 } d ? $"{d}\n({a.Mod})" : $"({a.Mod})";

    private static void Draw(UiDraw ui, InventoryScreen screen)
    {
        var me = Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;
        if (me.IsNone)
        {
            ui.TextDisabled("...");
            return;
        }
        foreach (var a in Attributes.Mods)
        {
            if (!a.Shown) continue;
            var r = ui.ValueRow(a.DisplayName, a.DisplayValue(a.Get(me)));
            if ((r & UiWidgetResult.Hovered) != 0) ui.Tooltip(Hover(a));
        }
    }

    /// <summary>Tests only.</summary>
    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _panel?.Dispose();
            _panel = null;
        }
    }
}
