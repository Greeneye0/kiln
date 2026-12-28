// SPDX-License-Identifier: MIT
// The geometry of the game's HUD parts as Kiln.Ui plans it (0.2.0-dev.33.1): where the player's layout puts a part, the edit
// (dx, dy, scale) that makes kiln-core's hooks draw it there, and the rectangle the game will draw. No state, no game: the
// scale pivot mirrors kiln-core's own rule (native/core/src/services/ui_gamehud_parts_core.h: auto_anchor, anchor_point,
// scaled_about), and a test pins both to the same numbers. docs/kiln/ui.md, "The game's own HUD parts".
namespace Kiln;

internal static class GameHudPartsPlan
{
    internal static bool IsPlayPart(GameHudPart part) => (uint)part < GameHudNative.PlayPartCount;

    internal const float MoveMax = 4000, ScaleMin = 0.5f, ScaleMax = 2;
    // The canvas height of UI units: the parts' space is a 1080-high canvas (kiln_ui_gamehud.h).
    internal const float CanvasHeight = 1080;

    private static readonly string[] Names =
        ["vitals", "buffs", "hotbar", "compass", "shroud", "quests", "oxygen", "loot", "boss", "crosshair", "chat", "notifications", "multitool", "stamina_ring", "mapEdge", "shroudMessage"];
    // Each part's name in Kiln's language: Kiln's own texts (runtime/locales/en.json "gamehud.part", KilnText), English
    // where a translation lacks it.
    private static readonly string[] TitleKeys =
    [
        "gamehud.part.vitals", "gamehud.part.buffs", "gamehud.part.hotbar", "gamehud.part.compass", "gamehud.part.shroud",
        "gamehud.part.quests", "gamehud.part.oxygen", "gamehud.part.loot", "gamehud.part.boss", "gamehud.part.crosshair",
        "gamehud.part.chat", "gamehud.part.notifications", "gamehud.part.multitool", "gamehud.part.stamina_ring", "gamehud.part.map_edge",
        "gamehud.part.shroud_message",
    ];

    internal static string Name(GameHudPart part) => (uint)part < (uint)Names.Length ? Names[(int)part] : "";

    /// <summary>The part's name for players ("Hotbar", "Quest tracker"), in Kiln's language; never null or empty.</summary>
    internal static string Title(GameHudPart part) => (uint)part < (uint)TitleKeys.Length ? KilnText.T(TitleKeys[(int)part]) : part.ToString();
    internal static string Id(GameHudPart part) => "game-" + Name(part);

    /// <summary>The part this one is laid out inside, or null: its move and its scale carry the inner part along. The game
    /// opens the oxygen and glider meter's scope inside the hotbar's (ui_game_hud_parts_sigdb_test.py checks it on every client
    /// build), and kiln-core takes the hotbar's move out of the meter's rectangle, as it takes the vitals' out of the buffs'.</summary>
    internal static GameHudPart? ParentOf(GameHudPart part) => part switch
    {
        GameHudPart.Buffs => GameHudPart.Vitals,
        GameHudPart.Shroud => GameHudPart.Compass,
        GameHudPart.Oxygen => GameHudPart.Hotbar,
        _ => null,
    };

    /// <summary>What <c>parts</c> reported for one part: its flags and the rectangle in UI units.</summary>
    internal readonly record struct Read(GameHudPart Part, bool Seen, bool Drawn, UiRect Rect);

    /// <summary>One part with an entry: the game's own rectangle, the layout to plan and the options of the entry.</summary>
    internal readonly record struct Input(GameHudPart Part, UiRect Game, HudPanelLayout Layout, HudPanelOptions Options);

    /// <summary>The outer part's transform an inner part sits under: about (PivotX, PivotY) by Scale, after the inner part
    /// was moved by (ShiftX, ShiftY) with its outer part.</summary>
    internal readonly record struct Parent(float PivotX, float PivotY, float Scale, float ShiftX, float ShiftY)
    {
        public static readonly Parent None = new(0, 0, 1, 0, 0);

        public UiRect Apply(UiRect r) =>
            new(PivotX + (r.X - PivotX) * Scale, PivotY + (r.Y - PivotY) * Scale, r.Width * Scale, r.Height * Scale);

        public (float X, float Y) Invert(float x, float y) => (PivotX + (x - PivotX) / Scale, PivotY + (y - PivotY) / Scale);
    }

    /// <summary>The plan of one part. Edit: what kiln-core is given. Own: where the game draws the part in its own frame (its
    /// outer part not moved or scaled). Screen: where it is drawn on the screen, in UI units. Under: the outer part's
    /// transform included in Screen.</summary>
    internal readonly record struct Result(GameHudPart Part, float Dx, float Dy, float Scale, UiRect Own, UiRect Screen, Parent Under);

    // kiln-core's auto_anchor, one axis: the third of the layer's clip area the rectangle's centre is in (0, 0.5 or 1), the
    // centre when the area is not usable. The same floats, the same thresholds.
    internal static float Pivot(float centre, float length)
    {
        if (!float.IsFinite(centre) || !float.IsFinite(length) || !(length > 1.0f)) return 0.5f;
        var f = centre / length;
        return f < 1.0f / 3 ? 0.0f : f > 2.0f / 3 ? 1.0f : 0.5f;
    }

    /// <summary>The point of <paramref name="place"/> a scale holds still, as kiln-core picks it (anchor_point of auto_anchor)
    /// in the space <c>0,0,spaceW,spaceH</c>.</summary>
    internal static (float X, float Y) PivotPoint(UiRect place, float spaceW, float spaceH)
    {
        var ax = Pivot(place.X + place.Width * 0.5f, spaceW);
        var ay = Pivot(place.Y + place.Height * 0.5f, spaceH);
        if (!(spaceW > 1.0f) || !(spaceH > 1.0f)) (ax, ay) = (0.5f, 0.5f);
        return (place.X + place.Width * ax, place.Y + place.Height * ay);
    }

    /// <summary>What kiln-core draws for a part laid out (moved, unscaled) at <paramref name="place"/> and scaled by
    /// <paramref name="s"/>: the rectangle scaled about the pivot point. <paramref name="shiftX"/>, <paramref name="shiftY"/> are the move of the part's
    /// outer part, which is in the layout the game scales about but not in <paramref name="place"/>.</summary>
    internal static UiRect Forward(UiRect place, float s, float shiftX, float shiftY, float spaceW, float spaceH)
    {
        var (px, py) = PivotPoint(place with { X = place.X + shiftX, Y = place.Y + shiftY }, spaceW, spaceH);
        px -= shiftX;
        py -= shiftY;
        return new(px + (place.X - px) * s, py + (place.Y - py) * s, place.Width * s, place.Height * s);
    }

    /// <summary>The place (the game's own rectangle moved) whose drawing at scale <paramref name="s"/> has the top left
    /// <paramref name="x"/>, <paramref name="y"/>. The pivot depends on where the part sits, so each axis tries the three
    /// pivots and keeps one that holds; where none does (a part on the edge of a third) the pivot of the wanted rectangle's
    /// centre, and the drawing then differs from the wanted one by less than the move of the pivot.</summary>
    internal static (float X, float Y) Solve(float x, float y, float w, float h, float s, float shiftX, float shiftY,
        float spaceW, float spaceH)
    {
        return (Axis(x, w, shiftX, spaceW), Axis(y, h, shiftY, spaceH));

        float Axis(float d, float size, float shift, float length)
        {
            foreach (var a in stackalloc float[] { 0.0f, 0.5f, 1.0f })
            {
                var place = d - a * size * (1 - s);
                if (Pivot(place + shift + size * 0.5f, length) == a) return place;
            }
            var near = Pivot(d + shift + size * s * 0.5f, length);
            return d - near * size * (1 - s);
        }
    }

    internal static bool InSpace(UiRect r, float spaceW, float spaceH) =>
        r.Width > 0 && r.Height > 0 && float.IsFinite(r.X) && float.IsFinite(r.Y) && float.IsFinite(r.Width) && float.IsFinite(r.Height)
        && r.X >= -0.5f && r.Y >= -0.5f && r.X + r.Width <= spaceW + 0.5f && r.Y + r.Height <= spaceH + 0.5f;

    /// <summary>Whether the measured space is the 1080-high canvas that layouts in units are planned on.</summary>
    internal static bool SpaceUsable(float spaceW, float spaceH) =>
        float.IsFinite(spaceW) && float.IsFinite(spaceH) && spaceW > 1 && Math.Abs(spaceH - CanvasHeight) <= 1;

    /// <summary>Whether <paramref name="o"/> are already the options <see cref="Options"/> would make (the tick then keeps them
    /// instead of a new record every frame).</summary>
    internal static bool SameOptions(HudPanelOptions o, GameHudPart part, UiRect game, bool scaleReady) =>
        o.Width == game.Width && o.Height == game.Height && o.Resizable == scaleReady && o.Anchor == HudAnchor.TopLeft
        && o.Units == HudPanelUnits.Canvas1080 && o.Title == Title(part);

    /// <summary>The options of a part's entry: the game's own rectangle in 1080-high canvas units, from the top left.</summary>
    internal static HudPanelOptions Options(GameHudPart part, UiRect game, bool scaleReady) => new()
    {
        Title = Title(part),
        Width = game.Width,
        Height = game.Height,
        Anchor = HudAnchor.TopLeft,
        Units = HudPanelUnits.Canvas1080,
        Resizable = scaleReady,
    };

    /// <summary>Plans the parts with entries. Outer parts first, so an inner part sees its outer part's edit. The layout of an
    /// inner part is relative to the game's own place inside its outer part: with no layout of its own it follows the outer part.</summary>
    internal static Result?[] Plan(IReadOnlyList<Input> inputs, float spaceW, float spaceH)
    {
        var results = new Result?[GameHudNative.PlayPartCount];
        Plan(inputs, spaceW, spaceH, results);
        return results;
    }

    /// <summary><see cref="Plan(IReadOnlyList{Input}, float, float)"/> into <paramref name="results"/> (one per part, cleared
    /// first), without allocating: the tick and the frame plan every frame while the parts are wanted.</summary>
    internal static void Plan(IReadOnlyList<Input> inputs, float spaceW, float spaceH, Result?[] results)
    {
        Array.Clear(results);
        for (var pass = 0; pass < 2; pass++)
            for (var n = 0; n < inputs.Count; n++)
            {
                var input = inputs[n];
                if (!IsPlayPart(input.Part)) continue;
                var parent = ParentOf(input.Part);
                if ((parent != null) != (pass == 1)) continue;
                var under = Parent.None;
                if (parent is { } outer && results[(int)outer] is { } o)
                {
                    var outerGame = default(UiRect);
                    for (var k = 0; k < inputs.Count; k++)
                        if (inputs[k].Part == outer) outerGame = inputs[k].Game;
                    var place = new UiRect(outerGame.X + o.Dx, outerGame.Y + o.Dy, outerGame.Width, outerGame.Height);
                    var (ox, oy) = PivotPoint(place, spaceW, spaceH);
                    under = new Parent(ox, oy, o.Scale, o.Dx, o.Dy);
                }
                results[(int)input.Part] = PlanOne(input, under, spaceW, spaceH);
            }
    }

    // The layout of a game part is the difference from the game's own place: OffsetX and OffsetY move the part (UI units), then
    // the scale happens about kiln-core's pivot at the moved place. Nothing in it depends on the display or on where the game
    // puts the part, so a saved layout holds on another aspect ratio, UI scale or game update. The anchor is not used.
    // A layout from a wider display can name a place that is off this one: a part whose centre would leave the screen is put
    // back inside, whole (Ui.Layouts; what the editor makes never leaves it).
    private static Result PlanOne(Input input, Parent under, float spaceW, float spaceH)
    {
        var r = At(input, input.Layout, under, spaceW, spaceH);
        if (!SpaceUsable(spaceW, spaceH)) return r;
        float cx = r.Screen.X + r.Screen.Width / 2, cy = r.Screen.Y + r.Screen.Height / 2;
        if (cx >= 0 && cx <= spaceW && cy >= 0 && cy <= spaceH) return r;
        var x = Math.Clamp(r.Screen.X, 0, Math.Max(0, spaceW - r.Screen.Width));
        var y = Math.Clamp(r.Screen.Y, 0, Math.Max(0, spaceH - r.Screen.Height));
        return At(input, MoveTo(input.Game, input.Layout, input.Options.Resizable, under, spaceW, spaceH, x, y), under, spaceW, spaceH);
    }

    private static Result At(Input input, HudPanelLayout layout, Parent under, float spaceW, float spaceH)
    {
        var game = input.Game;
        var dx = Math.Clamp(layout.OffsetX, -MoveMax, MoveMax);
        var dy = Math.Clamp(layout.OffsetY, -MoveMax, MoveMax);
        var s = input.Options.Resizable ? Math.Clamp(layout.Scale, ScaleMin, ScaleMax) : 1;
        var place = new UiRect(game.X + dx, game.Y + dy, game.Width, game.Height);
        var own = Forward(place, s, under.ShiftX, under.ShiftY, spaceW, spaceH);
        var screen = under.Apply(own with { X = own.X + under.ShiftX, Y = own.Y + under.ShiftY });
        return new Result(input.Part, dx, dy, s, own, screen, under);
    }

    /// <summary>The layout after the top left of the part's drawing on the screen was moved to (x, y) UI units: the screen
    /// position goes back through the outer part's transform and move, is kept inside the space, and the unscaled place that
    /// kiln-core's pivot draws there gives the new offsets.</summary>
    internal static HudPanelLayout MoveTo(UiRect game, HudPanelLayout layout, bool resizable, Parent under, float spaceW, float spaceH,
        float x, float y)
    {
        var s = resizable ? Math.Clamp(layout.Scale, ScaleMin, ScaleMax) : 1;
        var (lx, ly) = under.Invert(x, y);
        lx -= under.ShiftX;
        ly -= under.ShiftY;
        lx = Math.Clamp(lx, 0, Math.Max(0, spaceW - game.Width * s));
        ly = Math.Clamp(ly, 0, Math.Max(0, spaceH - game.Height * s));
        var (px, py) = Solve(lx, ly, game.Width, game.Height, s, under.ShiftX, under.ShiftY, spaceW, spaceH);
        return layout with
        {
            Anchor = HudAnchor.TopLeft,
            OffsetX = Math.Clamp(px - game.X, -MoveMax, MoveMax),
            OffsetY = Math.Clamp(py - game.Y, -MoveMax, MoveMax),
        };
    }
}
