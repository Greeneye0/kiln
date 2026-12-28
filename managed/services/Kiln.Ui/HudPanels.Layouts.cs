// SPDX-License-Identifier: MIT
// The HUD's side of a named UI layout (UiLayouts.cs): reads every piece's saved layout as one arrangement, and puts another one in
// place at once. The registered panels follow in their next frame, the game's own parts and the player's bars at the next UI tick.
namespace Kiln;

internal static partial class HudPanels
{
    /// <summary>The game parts a player can place (the crosshair has no place to arrange).</summary>
    internal static readonly IReadOnlyList<HudPanelKey> LayoutPartKeys =
        [.. Enum.GetValues<GameHudPart>().Where(p => GameHudPartsPlan.IsPlayPart(p) && p != GameHudPart.Crosshair).Select(p => GameKeys[(int)p])];

    /// <summary>The shared line boxes, by their anchor.</summary>
    internal static IReadOnlyList<HudPanelKey> LineBoxKeys => LineKeys;

    /// <summary>The part of the game's HUD a key names, or null.</summary>
    internal static GameHudPart? PartOf(HudPanelKey key) => Array.IndexOf(GameKeys, key) is var i and >= 0 ? (GameHudPart)i : null;

    /// <summary>The title a registered panel was given; null when it is not here.</summary>
    internal static string? TitleOf(HudPanelKey key)
    {
        lock (Gate) return Entries.TryGetValue(key, out var p) && p.Live ? p.Options.Title : null;
    }

    /// <summary>Whether a mod has a panel here.</summary>
    internal static bool HasPanelOf(string mod)
    {
        lock (Gate) return Entries.Values.Any(p => p.Live && p.Key.Mod == mod);
    }

    /// <summary>The HUD as it is saved now, every known piece named: one the player never touched is null ("where it belongs"), so
    /// calling the layout up later puts it back there too. A draft of an open editor is not in it.</summary>
    internal static UiLayoutData Capture(string name)
    {
        lock (Gate)
        {
            var (saved, bars) = HudLayouts.All();
            var width = LayoutWidthLocked();
            var pieces = new Dictionary<HudPanelKey, LayoutPiece?>();
            foreach (var k in LayoutPartKeys) pieces[k] = null;
            foreach (var k in LineKeys) pieces[k] = null;
            foreach (var p in Entries.Values)
                if (p.Live) pieces.TryAdd(p.Key, null);
            foreach (var (key, layout) in saved) pieces[key] = new LayoutPiece(layout);

            // where the saved layouts draw the game's parts: which third of the screen each is in now
            var plans = PlanSavedLocked(saved);
            foreach (var plan in plans)
            {
                if (plan is not { } r || !(width > 0) || !saved.TryGetValue(GameKeys[(int)r.Part], out var layout)) continue;
                var from = GameHudPartsPlan.ParentOf(r.Part) is { } outer && plans[(int)outer] is { } o
                    ? ThirdOf(o.Screen, _gameW)
                    : ThirdOf(Entries[GameKeys[(int)r.Part]].GameRect, _gameW);
                pieces[GameKeys[(int)r.Part]] = new LayoutPiece(layout, ThirdOf(r.Screen, _gameW) - from);
            }
            // a mod's panel is kept from the corner, edge or middle it is nearest to: the same place here, and the matching one on
            // another display
            foreach (var p in Entries.Values)
                if (p is { Live: true, GamePart: null, Group: null } && saved.TryGetValue(p.Key, out var layout))
                    pieces[p.Key] = new LayoutPiece(Nearest(p.Options, layout, p.Viewport));

            var place = BarsPlace.From(bars);
            if (width > 0)
            {
                // the bars are in the vitals, at the left of the game's HUD unless those were moved
                var vitals = plans[(int)GameHudPart.Vitals]?.Screen ?? new UiRect(40, 940, 430, 100);
                foreach (var bar in BarColors.Bars)
                    if (place.Of(bar) is { Dx: not 0 } b)
                        place = place.With(bar, b with { Follow = ThirdOf(vitals with { X = vitals.X + b.Dx }, width) - ThirdOf(vitals, width) });
            }
            return new UiLayoutData { Name = name, Width = width, Pieces = pieces, Bars = place };
        }
    }

    /// <summary>The display's width in units of a 1080-high screen: what the game measured, else the overlay's; 0 when neither is
    /// known yet.</summary>
    internal static float LayoutWidth()
    {
        lock (Gate) return LayoutWidthLocked();
    }

    private static float LayoutWidthLocked() =>
        _gameMeasured ? _gameW : _viewport.Valid ? MathF.Round(_viewport.Width / _viewport.Height * GameHudPartsPlan.CanvasHeight) : 0;

    private static float ThirdOf(UiRect r, float width) => GameHudPartsPlan.Pivot(r.X + r.Width / 2, width);

    private static GameHudPartsPlan.Result?[] PlanSavedLocked(Dictionary<HudPanelKey, HudPanelLayout> saved)
    {
        if (!_gameMeasured) return new GameHudPartsPlan.Result?[GameHudNative.PlayPartCount];
        var inputs = new List<GameHudPartsPlan.Input>();
        foreach (var p in Entries.Values)
            if (p.GamePart is { } part && p.Live)
                inputs.Add(new(part, p.GameRect, saved.TryGetValue(p.Key, out var l) ? GameLayout(p.Options, l) : HudLayout.Default(p.Options), p.Options));
        return GameHudPartsPlan.Plan(inputs, _gameW, _gameH);
    }

    /// <summary>The same place on <paramref name="viewport"/>, told from the anchor of the third of the screen the panel is in.</summary>
    internal static HudPanelLayout Nearest(HudPanelOptions options, HudPanelLayout layout, UiViewport viewport)
    {
        var g = HudLayout.Plan(options, layout, viewport);
        if (!(g.Scale > 0)) return layout;
        var column = (int)(GameHudPartsPlan.Pivot(g.Rect.X + g.Rect.Width / 2, viewport.Width) * 2);
        var row = (int)(GameHudPartsPlan.Pivot(g.Rect.Y + g.Rect.Height / 2, viewport.Height) * 2);
        var anchor = (HudAnchor)(row * 3 + column);
        if (anchor == layout.Anchor) return layout;
        var other = layout with { Anchor = anchor };
        // MoveTo keeps an offset whose edge is already there, so the first call starts from a place of its own
        var next = HudLayout.MoveTo(options, other with { OffsetX = 0, OffsetY = 0 }, viewport, g.Rect.X, g.Rect.Y);
        return HudLayout.Valid(next) ? next with { Scale = layout.Scale } : layout;
    }

    /// <summary>What <see cref="UseLayout"/> did.</summary>
    internal enum LayoutUse { Done, EditorOpen, NoProfile }

    /// <summary>Puts the layout's HUD pieces and bars in place, all at once, and answers what was there before for the same pieces
    /// (as a layout to go back to). While a HUD editor has the arrangement (a mod's, Kiln's own, unsaved changes to the bars) nothing
    /// changes: its draft would be put over the layout, or lost.</summary>
    internal static LayoutUse UseLayout(UiLayoutData layout, out UiLayoutData? before)
    {
        before = null;
        lock (Gate)
        {
            if (_editor != null) return LayoutUse.EditorOpen;
            var changes = layout.Pieces.ToDictionary(p => p.Key, p => p.Value?.Layout);
            if (HudLayouts.Exchange(changes, layout.Bars is { } bars ? bars.Over : null) is not { } was) return LayoutUse.NoProfile;
            foreach (var (key, value) in changes)
                if (Entries.TryGetValue(key, out var p))
                    p.Saved = value is not { } l ? null : p.GamePart != null ? GameLayout(p.Options, l) : HudLayout.Normalize(p.Options, l);
            before = new UiLayoutData
            {
                Name = layout.Name,
                Pieces = was.Panels.ToDictionary(p => p.Key, p => p.Value is { } l ? new LayoutPiece(l) : (LayoutPiece?)null),
                Bars = layout.Bars is null ? null : BarsPlace.From(was.Bars),
            };
        }
        // the game's own parts and the bars are moved from the game's UI tick
        GameHudParts.Want();
        PlayerBarEdits.SubscribeTick();
        return LayoutUse.Done;
    }
}
