// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>The units of a HUD panel's dimensions and offsets. Both axes use the same scale.</summary>
public enum HudPanelUnits
{
    /// <summary>Pixels at UI scale 1. The frame's UI scale applies to both dimensions and offsets.</summary>
    UiPixels,
    /// <summary>One unit is 1/1080 of the viewport height. Use this to follow the game's HUD on wider screens.</summary>
    Canvas1080,
}

/// <summary>The default placement and drawing options of a mod's own HUD panel.</summary>
public sealed record HudPanelOptions
{
    /// <summary>Label for a layout editor. Defaults to the panel id.</summary>
    public string? Title { get; init; }
    /// <summary>Width at scale 1, in <see cref="Units"/>. Must be positive and finite.</summary>
    public required float Width { get; init; }
    /// <summary>Height at scale 1, in <see cref="Units"/>. Must be positive and finite.</summary>
    public required float Height { get; init; }
    /// <summary>Where the panel's pivot sits on the viewport before adding the offsets.</summary>
    public HudAnchor Anchor { get; init; } = HudAnchor.TopLeft;
    /// <summary>Horizontal pivot on the panel, from 0 (left) to 1 (right). Null follows the current anchor.</summary>
    public float? PivotX { get; init; }
    /// <summary>Vertical pivot on the panel, from 0 (top) to 1 (bottom). Null follows the current anchor.</summary>
    public float? PivotY { get; init; }
    /// <summary>Distance right of the anchor in <see cref="Units"/>. Negative moves left.</summary>
    public float OffsetX { get; init; }
    /// <summary>Distance below the anchor in <see cref="Units"/>. Negative moves up.</summary>
    public float OffsetY { get; init; }
    /// <summary>Units for both dimensions and offsets. Defaults to <see cref="HudPanelUnits.UiPixels"/>.</summary>
    public HudPanelUnits Units { get; init; }
    /// <summary>Whether a player can change the uniform scale. The panel always shrinks to fit a small display.</summary>
    public bool Resizable { get; init; } = true;
    /// <summary>Smallest player scale. Defaults to 0.5.</summary>
    public float MinScale { get; init; } = 0.5f;
    /// <summary>Largest player scale. Defaults to 2.</summary>
    public float MaxScale { get; init; } = 2;
    /// <summary>Hide during play when <see cref="GameScreen.CoversWorld"/> is true. Defaults to false.</summary>
    public bool PlayHudOnly { get; init; }
    /// <summary>Optional sample drawn on the render thread during arrangement. Read the panel's pixel rectangle
    /// and scale in the callback. Keep it short and use snapshots, as for <see cref="Ui.Frame"/>.</summary>
    public Action<UiDraw>? Preview { get; init; }
}

/// <summary>A player's layout for one panel in the active profile, before fitting to the current display.</summary>
/// <param name="Anchor">Viewport anchor for this panel.</param>
/// <param name="OffsetX">Signed horizontal offset from the anchor, in the panel's units.</param>
/// <param name="OffsetY">Signed vertical offset from the anchor, in the panel's units.</param>
/// <param name="Scale">Uniform multiplier on the panel dimensions. Leaves the offsets unchanged.</param>
/// <param name="Hidden">Hide this panel during ordinary play.</param>
public readonly record struct HudPanelLayout(HudAnchor Anchor, float OffsetX, float OffsetY, float Scale = 1, bool Hidden = false);

internal readonly record struct HudPanelKey(string Mod, string Id);
internal readonly record struct HudPanelGeometry(UiRect Rect, UiPlacement Placement, float Scale);
