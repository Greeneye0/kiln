// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.HudLayoutTests;

public sealed class HudLayoutGeometryTests
{
    private static readonly HudPanelOptions Panel = new() { Width = 240, Height = 60 };

    [Theory]
    [InlineData(1920, 1080, 1)]
    [InlineData(2560, 1440, 1.5f)]
    [InlineData(3440, 1440, 2)]
    public void Canvas_uses_the_centre_plus_a_fraction_of_height(float width, float height, float uiScale)
    {
        var options = Panel with
        {
            Anchor = HudAnchor.Center, OffsetX = 324, OffsetY = -108, PivotX = 0, PivotY = 1,
            Units = HudPanelUnits.Canvas1080,
        };
        HudLayout.Validate(options);
        var vp = new UiViewport(width, height, uiScale);
        var layout = HudLayout.Default(options) with { Scale = 1.5f };
        var g = HudLayout.Plan(options, layout, vp);
        Assert.Equal(height / 1080 * 1.5f, g.Scale, 4);
        Assert.Equal(width / 2 + height * .3f, g.Rect.X, 3);
        Assert.Equal(height * .4f, g.Rect.Y + g.Rect.Height, 3);
        Assert.Equal(240 * g.Scale, g.Rect.Width, 3);
        Assert.Equal(g.Rect.Width / uiScale, g.Placement.Width, 3);
        Assert.Equal(g.Rect.X / width, g.Placement.Left, 5);
        Assert.Equal(.4f, g.Placement.Bottom, 5);
        var moved = HudLayout.MoveTo(options, layout, vp, width / 2, height / 2);
        var rect = HudLayout.Plan(options, moved, vp).Rect;
        Assert.Equal(width / 2, rect.X, 3);
        Assert.Equal(height / 2, rect.Y, 3);
        Assert.Equal(0, moved.OffsetX);
        Assert.Equal(90, moved.OffsetY, 3);
    }

    [Theory]
    [InlineData(1920, 1080, 1)]
    [InlineData(2560, 1440, 2)]
    public void Each_anchor_keeps_its_edge_and_ui_scaled_inset_on_resize(float width, float height, float scale)
    {
        var vp = new UiViewport(width, height, scale);
        foreach (var anchor in Enum.GetValues<HudAnchor>())
        {
            float ax = (int)anchor % 3 * .5f, ay = (int)anchor / 3 * .5f;
            var layout = new HudPanelLayout(anchor, ax == 1 ? -12 : 12, ay == 1 ? -15 : 15, 1.5f, true);
            var g = HudLayout.Plan(Panel, layout, vp);
            Assert.Equal(1.5f * scale, g.Scale);
            Assert.Equal(width * ax + layout.OffsetX * scale, g.Rect.X + ax * g.Rect.Width);
            Assert.Equal(height * ay + layout.OffsetY * scale, g.Rect.Y + ay * g.Rect.Height);
            Assert.Equal(90, g.Placement.Height);
            var moved = HudLayout.MoveTo(Panel, layout, vp, 160, 240);
            Assert.Equal(new UiRect(160, 240, 360 * scale, 90 * scale), HudLayout.Plan(Panel, moved, vp).Rect);
            Assert.Equal(layout, moved with { OffsetX = layout.OffsetX, OffsetY = layout.OffsetY });
        }
    }

    [Fact]
    public void Fit_is_uniform_and_does_not_change_the_saved_scale_or_other_axis()
    {
        var options = Panel with { Resizable = false };
        var layout = new HudPanelLayout(HudAnchor.BottomRight, -600, -50);
        var small = new UiViewport(60, 160, 2);
        var fitted = HudLayout.Plan(options, layout, small);
        Assert.Equal(.25f, fitted.Scale);
        Assert.Equal(new UiRect(0, 45, 60, 15), fitted.Rect);
        var moved = HudLayout.MoveTo(options, layout, small, 0, 5);
        Assert.Equal(layout with { OffsetY = -70 }, moved);
        Assert.Equal(new UiRect(240, 950, 480, 120), HudLayout.Plan(options, moved, new(1920, 1210, 2)).Rect);
        var overflow = new HudPanelLayout(HudAnchor.Center, float.MaxValue, float.MinValue);
        Assert.Equal(new UiRect(520, 0, 480, 120), HudLayout.Plan(Panel, overflow, new(1000, 660, 2)).Rect);
        Assert.Equal(default, HudLayout.Plan(Panel, layout, default));
        Assert.Equal(layout, HudLayout.MoveTo(Panel, layout, default, 1, 2));
    }

    [Fact]
    public void Fitted_scale_matches_the_rect_on_both_axes_even_when_the_ratio_rounds_up()
    {
        var options = Panel with { Width = 1664, Height = 416 };
        var viewport = new UiViewport(896, 720, 1);
        var layout = new HudPanelLayout(HudAnchor.BottomRight, 0, 0);
        var fitted = HudLayout.Plan(options, layout, viewport);
        Assert.Equal(options.Width * fitted.Scale, fitted.Rect.Width);
        Assert.Equal(options.Height * fitted.Scale, fitted.Rect.Height);
        Assert.Equal(viewport.Width, fitted.Rect.X + fitted.Rect.Width);
        Assert.Equal(viewport.Height, fitted.Rect.Y + fitted.Rect.Height);
        Assert.InRange(fitted.Rect.X, 0, .001f);
        Assert.Equal(layout, HudLayout.MoveTo(options, layout, viewport, fitted.Rect.X, fitted.Rect.Y));
    }

    [Fact]
    public void A_nonrepresentable_dimension_does_not_publish_a_drawable_zero_area_rect()
    {
        var layout = new HudPanelLayout(HudAnchor.Center, 10, 20, .5f);
        var viewport = new UiViewport(1920, 1080, 1);
        foreach (var options in new[] { Panel with { Width = float.Epsilon }, Panel with { Height = float.Epsilon } })
        {
            HudLayout.Validate(options);
            Assert.Equal(default, HudLayout.Plan(options, layout, viewport));
            Assert.Equal(layout, HudLayout.MoveTo(options, layout, viewport, 0, 0));
        }
    }

    [Fact]
    public void Saved_scale_follows_current_limits_and_invalid_edits_are_rejected()
    {
        var saved = new HudPanelLayout(HudAnchor.Center, -1, 2, 3, true);
        Assert.Equal(saved with { Scale = 2 }, HudLayout.Normalize(Panel, saved));
        Assert.Equal(saved with { Scale = 1 }, HudLayout.Normalize(Panel with { Resizable = false }, saved));
        Assert.Equal(.5f, HudLayout.Normalize(Panel, saved with { Scale = .1f }).Scale);
        Assert.Equal(1.2f, HudLayout.Default(Panel with { MinScale = 1.2f }).Scale);
        foreach (var value in new[] { saved with { Scale = 0 }, saved with { Scale = float.PositiveInfinity },
                                     saved with { OffsetY = float.NaN }, saved with { Anchor = (HudAnchor)99 } })
            Assert.ThrowsAny<ArgumentException>(() => HudLayout.Normalize(Panel, value));
        Assert.ThrowsAny<ArgumentException>(() => HudLayout.MoveTo(Panel, saved, new(200, 200, 1), float.NaN, 0));
        foreach (var options in new[] { Panel with { Width = 0 }, Panel with { Height = float.NaN },
            Panel with { Anchor = (HudAnchor)9 }, Panel with { Units = (HudPanelUnits)(-1) },
            Panel with { PivotX = -1 }, Panel with { PivotY = float.NaN }, Panel with { OffsetX = float.PositiveInfinity },
            Panel with { MinScale = 0 }, Panel with { MinScale = 3 }, Panel with { MaxScale = float.NaN } })
            Assert.ThrowsAny<ArgumentException>(() => HudLayout.Validate(options));
    }
}
