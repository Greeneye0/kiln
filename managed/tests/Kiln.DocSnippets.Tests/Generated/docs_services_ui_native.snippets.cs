// Made by tools/docs-site/snippets.py from docs/kiln/services/ui-native.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_services_ui_native_1
{
    using Kiln;
#line 48 "docs/kiln/services/ui-native.md"


public sealed class NativePanelExample
{
    private NativeUiPass? _pass;
    private float _radius = 8f;
    private int _sliderState;
    private bool _enabled = true;
    private float _scrollOffset;

    public void Start()
    {
        if (!Ui.NativePanel.Available) return;

        _pass = Ui.NativePanel.AddPass(NativeUiPart.Play, Draw, NativeUiPhase.After, order: 0);
    }

    [ClientMainThread]
    private void Draw(NativeUiDraw ui)
    {
        if (!ui.BeginLayer("myModPanel", fullScreen: true, layerOrder: 0x16)) return;
        ui.BeginBox(480f, 220f, 960f, 520f, key: 1);
        ui.FancyBox(0f, 0f, 960f, 520f, style: 8, alpha: 1f);
        ui.Text(32f, 28f, 896f, 40f, "MY MOD PANEL", new NativeUiTextStyle { Align = NativeUiTextAlign.Center });

        ui.Slider(48f, 96f, 864f, 48f, "Search Radius", 1f, 30f, ref _radius, ref _sliderState);
        ui.Toggle(48f, 156f, 864f, 48f, "Enabled", ref _enabled);

        if (ui.BeginScroll(stateKey: 0x42, x: 48f, y: 220f, width: 864f, height: 180f, scrollSpeed: 40f, ref _scrollOffset))
        {
            const string row = "Scrollable item row";
            var style = new NativeUiTextStyle { Variant = 3 };
            var size = ui.MeasureText(row, 820f, style);
            ui.Text(0f, 0f, 820f, size.Y > 0 ? size.Y : 32f, row, style);
            ui.EndScroll();
        }

        if (ui.Button(370f, 424f, 220f, 52f, "Close"))
        {
            _pass?.Dispose();
        }

        ui.EndBox();
        ui.EndLayer();
    }

    public void Stop() => _pass?.Dispose();
}
#line default
}

namespace DocSnippets.docs_services_ui_native_2
{
    using Kiln;
#line 134 "docs/kiln/services/ui-native.md"


public static class RecordedBadgeExample
{
    public static NativeUiList? Attach()
    {
        if (!Ui.NativePanel.Available) return null;

        return Ui.NativePanel.AddList(NativeUiPart.SpatialHud, b => b
            .PushUnderLayer("minimapHudLayer")
            .BeginLayer("myModBadge", fullScreen: true, layerOrder: 0x16)
            .BeginBox(24f, 24f, 240f, 56f)
            .FancyBox(0f, 0f, 240f, 56f)
            .Text(12f, 12f, 216f, 32f, "Badge Ready", new NativeUiTextStyle { Align = NativeUiTextAlign.Center })
            .EndBox()
            .EndLayer()
            .PopDrawOrder(),
            NativeUiPhase.After,
            order: 0);
    }
}
#line default
}

namespace DocSnippets.docs_services_ui_native_3
{
    using Kiln;
#line 241 "docs/kiln/services/ui-native.md"


public static class MenuTitle
{
    public static void Draw(NativeUiDraw ui)
    {
        if (!ui.TryStyle("namedStyles.menu.header1", out var heading)) return;
        if (ui.TryColor("menu.basicWidgetColorHighlighted", out var tint))
            heading = heading with { Color = tint };
        if (!ui.TryMetric("menu.fancyBox.frame.border.left", out var pad)) pad = 8;
        if (!ui.TrySize("preGame.playSelectTopRowTileSize", out var tile)) return;
        ui.Text(pad, pad, tile.X, 40, GameLanguage.Current, heading);
        if (ui.TryImage("primitives.separatorLineHorizontal.image", out var line))
            ui.Image(pad, pad + 40, tile.X, 2, line);
    }
}
#line default
}
