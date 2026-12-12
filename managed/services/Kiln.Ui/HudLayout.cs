// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Transforms a saved HUD layout to this frame's pixels and back. Only edits change the layout.</summary>
internal static class HudLayout
{
    public static void Validate(HudPanelOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        UiPlacer.CheckSize(options.Width, options.Height);
        if (!Enum.IsDefined(options.Units) || !Enum.IsDefined(options.Anchor) ||
            options.PivotX is { } x && !(x is >= 0 and <= 1) ||
            options.PivotY is { } y && !(y is >= 0 and <= 1) ||
            !float.IsFinite(options.OffsetX) || !float.IsFinite(options.OffsetY) ||
            !(options.MinScale > 0 && options.MaxScale >= options.MinScale && float.IsFinite(options.MaxScale)))
            throw new ArgumentException("Invalid HUD units, anchor, pivot, offset or scale range.", nameof(options));
    }

    public static HudPanelLayout Default(HudPanelOptions options) =>
        Normalize(options, new(options.Anchor, options.OffsetX, options.OffsetY));

    internal static bool Valid(HudPanelLayout layout) =>
        Enum.IsDefined(layout.Anchor) && float.IsFinite(layout.OffsetX) && float.IsFinite(layout.OffsetY)
        && layout.Scale > 0 && float.IsFinite(layout.Scale);

    public static HudPanelLayout Normalize(HudPanelOptions options, HudPanelLayout layout)
    {
        if (!Valid(layout)) throw new ArgumentException("Invalid HUD anchor, offsets or scale.", nameof(layout));
        var scale = options.Resizable ? Math.Clamp(layout.Scale, options.MinScale, options.MaxScale) : 1;
        return layout with { Scale = scale };
    }

    // Anchor positions run left to right on each of three rows. The default pivot follows changes of anchor.
    private static (float X, float Y) Anchor(HudAnchor anchor) => ((int)anchor % 3 * .5f, (int)anchor / 3 * .5f);

    private static double Unit(HudPanelOptions options, UiViewport viewport) =>
        options.Units == HudPanelUnits.Canvas1080 ? viewport.Height / 1080d : viewport.SafeScale;

    public static HudPanelGeometry Plan(HudPanelOptions options, HudPanelLayout layout, UiViewport viewport)
    {
        if (!viewport.Valid) return default;
        layout = Normalize(options, layout);
        var unit = Unit(options, viewport);
        // Keep the two axes at a single scale even when the declared minimum cannot fit. Offsets depend only on
        // the screen units. Use double intermediates so even large finite offsets reach the appropriate edge.
        var fit = Math.Min(viewport.Width / (double)options.Width, viewport.Height / (double)options.Height);
        var scale = (float)Math.Min(fit, unit * layout.Scale);
        if (!float.IsFinite(scale) || scale <= 0) return default;
        // Mods draw with Scale. If rounding the fit up would spill over an edge, reduce the common
        // multiplier by one float step instead of clipping just one dimension of their rectangle.
        if (options.Width * scale > viewport.Width || options.Height * scale > viewport.Height)
            scale = MathF.BitDecrement(scale);
        var w = options.Width * scale;
        var h = options.Height * scale;
        if (w <= 0 || h <= 0) return default;
        var (ax, ay) = Anchor(layout.Anchor);
        var x = (float)Math.Clamp(viewport.Width * ax + unit * layout.OffsetX - (options.PivotX ?? ax) * w, 0, viewport.Width - w);
        var y = (float)Math.Clamp(viewport.Height * ay + unit * layout.OffsetY - (options.PivotY ?? ay) * h, 0, viewport.Height - h);
        var placement = UiPlacement.FromPixels(viewport, x, y, w, h);
        if (!float.IsFinite(placement.Width) || !float.IsFinite(placement.Height)) return default;
        return new(new(x, y, w, h), placement, scale);
    }

    /// <summary>Set the top left in pixels. A drag along one axis leaves the other axis's saved offset intact,
    /// even if the current display temporarily pushes that edge in.</summary>
    public static HudPanelLayout MoveTo(HudPanelOptions options, HudPanelLayout layout, UiViewport viewport, float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) throw new ArgumentException("HUD coordinates must be finite.");
        var geometry = Plan(options, layout, viewport);
        if (geometry.Scale == 0) return layout;
        var rect = geometry.Rect;
        var (ax, ay) = Anchor(layout.Anchor);
        var unit = Unit(options, viewport);
        x = Math.Clamp(x, 0, viewport.Width - rect.Width);
        y = Math.Clamp(y, 0, viewport.Height - rect.Height);
        return Normalize(options, layout with
        {
            OffsetX = x == rect.X ? layout.OffsetX : (float)(((double)x + (options.PivotX ?? ax) * rect.Width - ax * viewport.Width) / unit),
            OffsetY = y == rect.Y ? layout.OffsetY : (float)(((double)y + (options.PivotY ?? ay) * rect.Height - ay * viewport.Height) / unit),
        });
    }
}
