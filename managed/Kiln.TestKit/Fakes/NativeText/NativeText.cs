// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text;

namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    /// <summary>Runs a text-only UI pass on the harness thread. MeasureText estimates wrapping using
    /// fixed-width characters and 20-unit lines. Text draws nothing. Other widgets are unavailable.
    /// Since 1.0.</summary>
    public void DrawNativeText(Action<NativeUiDraw> draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        Run(() =>
        {
            var ui = new NativeUiDraw(EstimateText);
            try { draw(ui); }
            finally { ui.Deactivate(); }
        });
    }

    private static Vector2 EstimateText(string text, float width, NativeUiTextStyle style)
    {
        float advance = style.Variant == 3 ? 11 : 10;
        float line = 0, widest = 0, height = 20;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == '\r') continue;
            if (rune.Value == '\n' || (line > 0 && line + advance > width))
            {
                height += 20;
                line = 0;
                if (rune.Value == '\n') continue;
            }
            line += advance;
            widest = Math.Max(widest, line);
        }
        return new Vector2(Math.Min(widest, width), height);
    }
}
