// SPDX-License-Identifier: MIT
// The HUD editor's model, without drawing (the HUD page, PageHud.cs, and the arrange mode, HudArrange.cs, both use it; tests
// run it with plain numbers): one entry for each thing the editor can arrange (the game's own HUD parts, mods' panels, the shared
// line boxes, all from Hud.Panels, plus the game parts the game has not shown yet), their groups and state badges, hit
// testing, dragging with the pointer's grab offset, snapping, nudging, scale steps, and the draft's dirty tracking. The numbers
// are display pixels unless a comment says otherwise. docs/kiln/ui.md, "Mod HUD panels" and "The game's own HUD parts".
namespace Kiln;

/// <summary>Which group of the editor an entry belongs to.</summary>
internal enum HudGroupKind
{
    /// <summary>The game's own HUD parts (vitals, hotbar, compass ...).</summary>
    Game = 0,
    /// <summary>A mod's own panels (one group a mod).</summary>
    Mods = 1,
    /// <summary>The shared line boxes of Kiln's HUD lines.</summary>
    Lines = 2,
    /// <summary>The player's own bars (health, mana, stamina), arranged in the arrange mode only (HudBarsArrange.cs).</summary>
    Bars = 3,
}

/// <summary>Why an entry has no rectangle to draw (and so cannot be picked on screen).</summary>
internal enum HudNoRect
{
    /// <summary>It has one.</summary>
    None = 0,
    /// <summary>A game part the game has not shown yet (the boss bar appears with a boss).</summary>
    NotSeen = 1,
    /// <summary>Registered, but no frame measured it yet (a panel just added, a line box with nothing drawn).</summary>
    NotMeasured = 2,
    /// <summary>A game part the game shows, but not inside the measured HUD space (Kiln cannot arrange it on this display).</summary>
    NoPlace = 3,
}

/// <summary>One thing the editor can arrange: a detached copy of a <see cref="HudPanelSnapshot"/>, or a game part with no entry yet.</summary>
/// <param name="ModId">The owner's id (<c>@kiln</c> for the game's parts and the line boxes).</param>
/// <param name="Id">The panel's id.</param>
/// <param name="Title">The editor's label as the snapshot gives it (English for a game part: HudNames localizes it).</param>
/// <param name="Owner">The owner's display name ("Game" for the parts, "Kiln" for the line boxes).</param>
/// <param name="Kind">Its group.</param>
/// <param name="Rect">Where it is drawn now, in display pixels; empty without one.</param>
/// <param name="Resizable">The scale may change.</param>
/// <param name="MinScale">The smallest scale.</param>
/// <param name="MaxScale">The largest scale.</param>
/// <param name="Layout">The layout in effect, an open arrangement's draft included.</param>
/// <param name="Defaults">The layout a reset restores.</param>
/// <param name="Part">The game part, for an entry of one.</param>
/// <param name="Line">The original anchor of a line box.</param>
/// <param name="Why">Why there is no rectangle.</param>
internal sealed record HudEntry(string ModId, string Id, string Title, string Owner, HudGroupKind Kind, UiRect Rect, bool Resizable,
    float MinScale, float MaxScale, HudPanelLayout Layout, HudPanelLayout Defaults, GameHudPart? Part = null, HudAnchor? Line = null,
    HudNoRect Why = HudNoRect.None)
{
    /// <summary>The entry's identity: mod id and panel id.</summary>
    public string Key => ModId + "/" + Id;

    /// <summary>It has a rectangle on the screen (so it is drawn, picked and moved on screen).</summary>
    public bool HasRect => Why == HudNoRect.None && Rect.Width > 0 && Rect.Height > 0 && float.IsFinite(Rect.X) && float.IsFinite(Rect.Y) &&
                           float.IsFinite(Rect.Width) && float.IsFinite(Rect.Height);

    /// <summary>The rectangle's area (0 without one).</summary>
    public float Area => HasRect ? Rect.Width * Rect.Height : 0;

    /// <summary>Can be edited at all: a registered entry (a game part not seen yet has no panel to edit).</summary>
    public bool Editable => Why is HudNoRect.None or HudNoRect.NotMeasured;
}

/// <summary>What the editor shows of an entry's state.</summary>
internal enum HudBadgeKind
{
    /// <summary>Not at its own place.</summary>
    Moved = 0,
    /// <summary>Not at its own size.</summary>
    Scaled = 1,
    /// <summary>Hidden in play.</summary>
    Hidden = 2,
}

/// <summary>A group of the page's list.</summary>
/// <param name="Kind">Which.</param>
/// <param name="Caption">A mod's name for <see cref="HudGroupKind.Mods"/>; empty for the other two (the page words them).</param>
/// <param name="Entries">Its entries in the editor's order.</param>
internal sealed record HudGroup(HudGroupKind Kind, string Caption, IReadOnlyList<HudEntry> Entries);

/// <summary>Building entries from what Kiln reports.</summary>
internal static class HudEntries
{
    /// <summary>The entry of a snapshot of <see cref="Hud.Panels"/>.</summary>
    public static HudEntry From(HudPanelSnapshot s)
    {
        var kind = s.GamePart != null ? HudGroupKind.Game : s.LineGroup != null ? HudGroupKind.Lines : HudGroupKind.Mods;
        var rect = s.Scale > 0 ? s.Rect : default;
        var why = rect.Width > 0 && rect.Height > 0 ? HudNoRect.None : HudNoRect.NotMeasured;
        return new HudEntry(s.ModId, s.Id, s.Title, s.ModName, kind, rect, s.Resizable, s.MinScale, s.MaxScale, s.Layout, s.Defaults,
            s.GamePart, s.LineGroup, why);
    }

    /// <summary>Every snapshot plus a greyed entry for each missing play HUD part that supports a layout.</summary>
    public static IReadOnlyList<HudEntry> Build(IEnumerable<HudPanelSnapshot> panels, IEnumerable<GameHudPartInfo> parts) =>
        Merge(panels.Select(From), parts.Select(p => (p.Part, p.Seen)));

    /// <summary><paramref name="entries"/> and an entry for each missing play part in <paramref name="parts"/>, except the
    /// crosshair (its rectangle is not in screen space: Kiln offers it to no layout): <see cref="HudNoRect.NotSeen"/> for a part
    /// the game has not shown, <see cref="HudNoRect.NoPlace"/> for one it shows that has no entry.</summary>
    public static IReadOnlyList<HudEntry> Merge(IEnumerable<HudEntry> entries, IEnumerable<(GameHudPart Part, bool Seen)> parts)
    {
        var all = entries.ToList();
        var have = all.Where(e => e.Part != null).Select(e => e.Part!.Value).ToHashSet();
        foreach (var (part, seen) in parts)
        {
            if (!GameHudPartsPlan.IsPlayPart(part) || part == GameHudPart.Crosshair || have.Contains(part)) continue;
            all.Add(Unseen(part, seen));
        }
        return all;
    }

    /// <summary>A game part with no entry: greyed in the list, with the reason it has no rectangle.</summary>
    public static HudEntry Unseen(GameHudPart part, bool seen)
    {
        var none = new HudPanelLayout(HudAnchor.TopLeft, 0, 0);
        return new HudEntry("@kiln", GameHudPartsPlan.Id(part), GameHudPartsPlan.Title(part), "Game", HudGroupKind.Game, default, false,
            GameHudPartsPlan.ScaleMin, GameHudPartsPlan.ScaleMax, none, none, part, null, seen ? HudNoRect.NoPlace : HudNoRect.NotSeen);
    }

    /// <summary>What differs from the entry's defaults: moved, scaled, hidden.</summary>
    public static IReadOnlyList<HudBadgeKind> Badges(HudEntry e)
    {
        var l = new List<HudBadgeKind>(3);
        if (Moved(e)) l.Add(HudBadgeKind.Moved);
        if (Scaled(e)) l.Add(HudBadgeKind.Scaled);
        if (e.Layout.Hidden != e.Defaults.Hidden) l.Add(HudBadgeKind.Hidden);
        return l;
    }

    /// <summary>The entry is not at its default place.</summary>
    public static bool Moved(HudEntry e) =>
        e.Layout.Anchor != e.Defaults.Anchor || Differs(e.Layout.OffsetX, e.Defaults.OffsetX, 0.01f) || Differs(e.Layout.OffsetY, e.Defaults.OffsetY, 0.01f);

    /// <summary>The entry is not at its default size (only an entry whose scale can change).</summary>
    public static bool Scaled(HudEntry e) => e.Resizable && Differs(e.Layout.Scale, e.Defaults.Scale, 0.0005f);

    /// <summary>Anything differs from the defaults (a reset would change it).</summary>
    public static bool Edited(HudEntry e) => Badges(e).Count > 0;

    /// <summary>The scale as the page says it: "1.25" (two decimals at most, no trailing zeros, no culture).</summary>
    public static string ScaleText(float scale) =>
        (MathF.Round(scale * 100) / 100).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    internal static bool Differs(float a, float b, float tolerance) => !(MathF.Abs(a - b) <= tolerance);

    /// <summary>Both layouts say the same (offsets within a hundredth of a unit, scales within 0.0005).</summary>
    internal static bool Same(HudPanelLayout a, HudPanelLayout b) =>
        a.Anchor == b.Anchor && a.Hidden == b.Hidden && !Differs(a.OffsetX, b.OffsetX, 0.01f) && !Differs(a.OffsetY, b.OffsetY, 0.01f) &&
        !Differs(a.Scale, b.Scale, 0.0005f);
}

/// <summary>The editor's list: groups and order.</summary>
internal static class HudList
{
    /// <summary>The game's parts (in the order of <see cref="GameHudPart"/>, so a part sits right after the one it is inside), the
    /// player's bars (the arrange mode's), then each mod's panels (mods by name, panels by title), then the line boxes (by their anchor). An empty group is left out.</summary>
    public static IReadOnlyList<HudGroup> Groups(IEnumerable<HudEntry> entries)
    {
        var all = entries.ToList();
        var groups = new List<HudGroup>();
        var game = all.Where(e => e.Kind == HudGroupKind.Game).OrderBy(e => e.Part is { } p ? (int)p : int.MaxValue).ThenBy(e => e.Key, StringComparer.Ordinal).ToList();
        if (game.Count > 0) groups.Add(new HudGroup(HudGroupKind.Game, "", game));
        var bars = all.Where(e => e.Kind == HudGroupKind.Bars).OrderBy(e => e.Key, StringComparer.Ordinal).ToList();
        if (bars.Count > 0) groups.Add(new HudGroup(HudGroupKind.Bars, "", bars));
        foreach (var mod in all.Where(e => e.Kind == HudGroupKind.Mods).GroupBy(e => e.ModId, StringComparer.Ordinal)
                     .OrderBy(g => g.First().Owner, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Key, StringComparer.Ordinal))
            groups.Add(new HudGroup(HudGroupKind.Mods, mod.First().Owner,
                mod.OrderBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Key, StringComparer.Ordinal).ToList()));
        var lines = all.Where(e => e.Kind == HudGroupKind.Lines).OrderBy(e => e.Line is { } a ? (int)a : int.MaxValue).ThenBy(e => e.Key, StringComparer.Ordinal).ToList();
        if (lines.Count > 0) groups.Add(new HudGroup(HudGroupKind.Lines, "", lines));
        return groups;
    }

    /// <summary>The entries of <see cref="Groups"/> in one list: the order Tab and the controller's pick step through.</summary>
    public static IReadOnlyList<HudEntry> Flat(IReadOnlyList<HudGroup> groups) => groups.SelectMany(g => g.Entries).ToList();

    /// <summary>The entry <paramref name="delta"/> steps from <paramref name="current"/> among those with a rectangle (the others
    /// cannot be picked), wrapping. With no current one (or one that is gone): the first for a forward step, the last for a
    /// backward step. Null when none has a rectangle.</summary>
    public static string? Step(IReadOnlyList<HudEntry> ordered, string? current, int delta)
    {
        var pickable = ordered.Where(e => e.HasRect).ToList();
        if (pickable.Count == 0) return null;
        var at = current is null ? -1 : pickable.FindIndex(e => e.Key == current);
        if (at < 0) return delta >= 0 ? pickable[0].Key : pickable[^1].Key;
        var n = pickable.Count;
        return pickable[(((at + delta) % n) + n) % n].Key;
    }

    /// <summary>The entry itself and what moves with it: a game part's inner parts and the part it is inside (the outer part's
    /// move carries the inner part along), so snapping never aims at them.</summary>
    public static IReadOnlySet<string> Family(HudEntry e, IEnumerable<HudEntry> all)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { e.Key };
        if (e.Part is not { } part) return keys;
        var parent = GameHudPartsPlan.ParentOf(part);
        foreach (var o in all)
        {
            if (o.Part is { } p && (p == parent || GameHudPartsPlan.ParentOf(p) == part)) keys.Add(o.Key);
            else if (part == GameHudPart.Vitals && HudBarItems.IsBar(o)) keys.Add(o.Key);
        }
        return keys;
    }

    /// <summary>The entry is a game part laid out inside another (buffs inside the vitals, the shroud inside the compass, the
    /// oxygen meter inside the hotbar): the editor says moving the outer part moves it too.</summary>
    public static bool IsInner(HudEntry e) => e.Part is { } p && GameHudPartsPlan.ParentOf(p) != null;
}

/// <summary>Hit testing, dragging, snapping, nudging and scale steps.</summary>
internal static class HudGeometry
{
    /// <summary>The scale a step changes by (the wheel's notch, a key, a trigger's tick).</summary>
    public const float ScaleStep = 0.05f;

    /// <summary>The entry under the point: of those with a rectangle that holds it (left and top edge in, right and bottom edge
    /// out) the smallest by area, so a part inside another can be picked; of equal ones the later in the list (drawn on top).
    /// Hidden entries count. Null when none holds it.</summary>
    public static HudEntry? Pick(IReadOnlyList<HudEntry> entries, float x, float y)
    {
        HudEntry? best = null;
        foreach (var e in entries)
        {
            if (!e.HasRect) continue;
            var r = e.Rect;
            if (x < r.X || x >= r.X + r.Width || y < r.Y || y >= r.Y + r.Height) continue;
            if (best is null || e.Area <= best.Area) best = e;
        }
        return best;
    }

    /// <summary>Where the pointer took hold of a rectangle: its offset from the rectangle's top left.</summary>
    public readonly record struct Grab(float DX, float DY);

    /// <summary>The grab of <paramref name="rect"/> at the pointer (<paramref name="px"/>, <paramref name="py"/>).</summary>
    public static Grab GrabAt(UiRect rect, float px, float py) => new(px - rect.X, py - rect.Y);

    /// <summary>The top left a drag asks for: the pointer less the grab, kept inside <paramref name="screen"/> (a rectangle
    /// larger than the screen sits at its top left).</summary>
    public static (float X, float Y) DragTo(Grab grab, float px, float py, float width, float height, UiRect screen) =>
        Inside(px - grab.DX, py - grab.DY, width, height, screen);

    /// <summary>The top left <paramref name="x"/>, <paramref name="y"/> of a <paramref name="width"/> x <paramref name="height"/>
    /// rectangle moved inside <paramref name="screen"/>.</summary>
    public static (float X, float Y) Inside(float x, float y, float width, float height, UiRect screen)
    {
        var maxX = screen.X + screen.Width - width;
        var maxY = screen.Y + screen.Height - height;
        return (Math.Clamp(x, screen.X, Math.Max(screen.X, maxX)), Math.Clamp(y, screen.Y, Math.Max(screen.Y, maxY)));
    }

    /// <summary>A snapped position and the lines it snapped to (screen coordinates; null: none on that axis).</summary>
    public readonly record struct Snapped(float X, float Y, float? GuideX, float? GuideY);

    /// <summary>How near an edge or centre line must come for the snap to take it, for a display this high: 6 pixels at 1080,
    /// at least 4.</summary>
    public static float SnapThreshold(float displayHeight) => Math.Max(4f, 6f * displayHeight / 1080f);

    /// <summary>The position <paramref name="x"/>, <paramref name="y"/> of a rectangle <paramref name="width"/> x
    /// <paramref name="height"/>, moved onto the nearest line within <paramref name="threshold"/> of the screen's edges and
    /// centre lines and of <paramref name="others"/>' edges and centre lines, each axis on its own (the rectangle's left,
    /// centre or right line to a line of the target). Unchanged and without guides when <paramref name="enabled"/> is false or
    /// <paramref name="bypass"/> (Alt held) is true. Never leaves the screen.</summary>
    public static Snapped Snap(float x, float y, float width, float height, UiRect screen, IEnumerable<UiRect> others, float threshold,
        bool enabled, bool bypass)
    {
        if (!enabled || bypass) return new(x, y, null, null);
        var xs = new List<float> { screen.X, screen.X + screen.Width / 2, screen.X + screen.Width };
        var ys = new List<float> { screen.Y, screen.Y + screen.Height / 2, screen.Y + screen.Height };
        foreach (var o in others)
        {
            if (!(o.Width > 0 && o.Height > 0)) continue;
            xs.Add(o.X);
            xs.Add(o.X + o.Width / 2);
            xs.Add(o.X + o.Width);
            ys.Add(o.Y);
            ys.Add(o.Y + o.Height / 2);
            ys.Add(o.Y + o.Height);
        }
        var (nx, gx) = Axis(x, width, xs, threshold);
        var (ny, gy) = Axis(y, height, ys, threshold);
        var (cx, cy) = Inside(nx, ny, width, height, screen);
        return new(cx, cy, cx == nx ? gx : null, cy == ny ? gy : null);

        static (float Pos, float? Guide) Axis(float pos, float size, List<float> lines, float threshold)
        {
            var best = float.PositiveInfinity;
            float delta = 0, guide = 0;
            Span<float> mines = [pos, pos + size / 2, pos + size];
            foreach (var line in lines)
                foreach (var mine in mines)
                {
                    var d = line - mine;
                    if (MathF.Abs(d) < MathF.Abs(best)) (best, delta, guide) = (d, d, line);
                }
            return MathF.Abs(best) <= threshold ? (pos + delta, guide) : (pos, null);
        }
    }

    /// <summary>The top left after an arrow key: one pixel a press (<paramref name="stepsX"/> and <paramref name="stepsY"/> give
    /// the direction by their sign), ten with Shift, kept inside the screen.</summary>
    public static (float X, float Y) Nudge(UiRect rect, int stepsX, int stepsY, bool shift, UiRect screen)
    {
        var d = shift ? 10 : 1;
        return Inside(rect.X + Math.Sign(stepsX) * d, rect.Y + Math.Sign(stepsY) * d, rect.Width, rect.Height, screen);
    }

    /// <summary>The scale <paramref name="steps"/> notches from the entry's (up positive): the next multiple of
    /// <see cref="ScaleStep"/> in that direction, within the entry's limits. Null when the entry cannot be scaled, or is at the
    /// limit that way (nothing to change).</summary>
    public static float? ScaleBy(HudEntry e, int steps)
    {
        if (!e.Resizable || steps == 0 || !float.IsFinite(e.Layout.Scale)) return null;
        var cur = e.Layout.Scale;
        var units = cur / ScaleStep;
        var whole = steps > 0 ? MathF.Floor(units + 0.001f) : MathF.Ceiling(units - 0.001f);
        var next = MathF.Round((whole + steps) * ScaleStep, 2);
        next = Math.Clamp(next, e.MinScale, e.MaxScale);
        return MathF.Abs(next - cur) < 0.0005f ? null : next;
    }
}

/// <summary>The draft of an arrangement: the layouts when it began, and what differs now.</summary>
internal sealed class HudDraft
{
    private readonly Dictionary<string, HudPanelLayout> _base = new(StringComparer.Ordinal);

    /// <summary>Takes the entries' layouts as the starting point (what an Apply would leave unchanged).</summary>
    public void Begin(IEnumerable<HudEntry> entries)
    {
        _base.Clear();
        foreach (var e in entries)
            if (e.Editable) _base[e.Key] = e.Layout;
    }

    /// <summary>Entries registered after the arrangement began count from their first layout.</summary>
    public void Note(IEnumerable<HudEntry> entries)
    {
        foreach (var e in entries)
            if (e.Editable) _base.TryAdd(e.Key, e.Layout);
    }

    /// <summary>The entry's layout differs from the one it began with.</summary>
    public bool IsChanged(HudEntry e) => _base.TryGetValue(e.Key, out var b) && !HudEntries.Same(b, e.Layout);

    /// <summary>Any of the entries differs from how it began: an Apply would write something, and Esc asks first.</summary>
    public bool Dirty(IEnumerable<HudEntry> now) => now.Any(IsChanged);

    /// <summary>How many entries differ.</summary>
    public int Changed(IEnumerable<HudEntry> now) => now.Count(IsChanged);
}

/// <summary>What Esc, B or the Cancel button asks of the arrange mode.</summary>
internal enum HudExit
{
    /// <summary>Nothing unsaved: close at once.</summary>
    Close = 0,
    /// <summary>Unsaved changes: ask whether to discard them.</summary>
    Ask = 1,
}

/// <summary>Whole steps out of a continuous amount (a stick's push, a trigger's pull) over frames: the remainder carries on.</summary>
internal sealed class HudAccumulator
{
    private float _rest;

    /// <summary>Adds <paramref name="amount"/> (steps, may be fractional or negative) and answers the whole steps that came due
    /// (toward zero); the rest waits for the next call.</summary>
    public int Add(float amount)
    {
        if (!float.IsFinite(amount)) return 0;
        _rest += amount;
        var whole = (int)MathF.Truncate(_rest);
        _rest -= whole;
        return whole;
    }

    /// <summary>Forgets the remainder (the input let go).</summary>
    public void Clear() => _rest = 0;
}

/// <summary>The controller's continuous inputs in the arrange mode.</summary>
internal static class HudPadMotion
{
    /// <summary>Pixels a second at full tilt on a 1080-high display (scaled by the display's height).</summary>
    public const float StickSpeed = 900f;

    /// <summary>Scale a second at a full trigger.</summary>
    public const float TriggerRate = 0.6f;

    /// <summary>The pixels the left stick moves in <paramref name="seconds"/>: the push squared on its way (fine control near
    /// the middle, full speed at the edge), per axis, down is positive.</summary>
    public static (float X, float Y) Stick(float stickX, float stickY, float seconds, float displayHeight)
    {
        if (!(seconds > 0) || !float.IsFinite(stickX) || !float.IsFinite(stickY)) return (0, 0);
        var mag = MathF.Min(1, MathF.Sqrt(stickX * stickX + stickY * stickY));
        if (mag <= 0) return (0, 0);
        var k = mag * mag * StickSpeed * (displayHeight / 1080f) * seconds;  // the length is the squared push; the direction the stick's
        return (stickX / mag * k, -stickY / mag * k);
    }

    /// <summary>The scale notches the triggers ask in <paramref name="seconds"/> (the right one up, the left one down, as
    /// fractions of a notch).</summary>
    public static float Triggers(float left, float right, float seconds) =>
        !(seconds > 0) ? 0 : (Math.Clamp(right, 0, 1) - Math.Clamp(left, 0, 1)) * TriggerRate / HudGeometry.ScaleStep * seconds;
}

/// <summary>Where the arrange mode's panel stands so it never covers the selection.</summary>
internal static class HudDock
{
    /// <summary>The margin from the display's edge, in pixels.</summary>
    public const float Margin = 24;

    /// <summary>The panel's new top left when it covers <paramref name="selection"/>: the same height at the other side of the
    /// display (the left edge when it stands in the right half, else the right edge), when that side is clear of the selection.
    /// Null: leave it (it does not cover the selection, or neither side is clear).</summary>
    public static (float X, float Y)? Avoid(UiRect panel, UiRect? selection, UiRect screen)
    {
        if (selection is not { } s || !Overlaps(panel, s) || !(panel.Width > 0)) return null;
        var slack = Math.Max(0f, screen.Width - panel.Width);
        var m = slack >= 2 * Margin ? Margin : 0f;
        var left = screen.X + m;
        var right = screen.X + slack - m;
        var inRight = panel.X + panel.Width / 2 > screen.X + screen.Width / 2;
        var other = inRight ? left : right;
        var moved = panel with { X = other };
        return Overlaps(moved, s) ? null : (other, panel.Y);
    }

    private static bool Overlaps(UiRect a, UiRect b) =>
        a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
}
