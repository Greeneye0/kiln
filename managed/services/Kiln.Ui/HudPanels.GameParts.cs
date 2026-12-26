// SPDX-License-Identifier: MIT
// The game's own HUD parts as entries of Hud.Panels (0.2.0-dev.33.1): key mod "@kiln", id "game-<name>", owner "Game", like
// the shared line boxes' "hud-lines-<anchor>". An entry's default options are the game's own rectangle in 1080-high canvas
// units from the top left. Kiln draws nothing for it: GameHudParts turns the entries' effective layouts (saved, or an open
// arrangement's draft) into the edit set kiln-core applies. docs/kiln/ui.md, "The game's own HUD parts".
namespace Kiln;

internal static partial class HudPanels
{
    private const string GameMod = "@kiln";
    private const string GamePrefix = "game-";
    private static readonly HudPanelKey[] GameKeys = Enum.GetValues<GameHudPart>().Where(GameHudPartsPlan.IsPlayPart).Select(p => new HudPanelKey(GameMod, GamePrefix + GameHudPartsPlan.Name(p))).ToArray();
    private static float _gameW = 1920, _gameH = 1080;
    private static bool _gameMeasured;  // the last read of the parts gave a measured space of the 1080-high canvas (under Gate)
    // ComputeGameLocked's buffers (under Gate): the tick and the frame plan every frame while the parts are wanted
    private static readonly List<GameHudPartsPlan.Input> GameInputs = new(GameHudNative.PlayPartCount);
    private static readonly GameHudPartsPlan.Result?[] GamePlans = new GameHudPartsPlan.Result?[GameHudNative.PlayPartCount];

    /// <summary>One part's plan as the tick needs it: the edit and the rectangle on screen in UI units.</summary>
    internal readonly record struct GameSnapshot(bool HasEntry, bool Hidden, float Dx, float Dy, float Scale, UiRect ScreenUnits);

    /// <summary>A game part's layout is the difference from the game's own place: the anchor is always the top left.</summary>
    internal static HudPanelLayout GameLayout(HudPanelOptions options, HudPanelLayout layout) =>
        HudLayout.Normalize(options, layout with { Anchor = HudAnchor.TopLeft });

    /// <summary>The key of one of the parts' entries (<c>@kiln</c> / <c>game-vitals</c> ...). A saved entry under any other
    /// <c>game-</c> id (a newer Kiln's part, a hand edit) is kept in the file but names nothing here.</summary>
    internal static bool IsGameKey(HudPanelKey key) => Array.IndexOf(GameKeys, key) >= 0;

    /// <summary>Makes an entry of each part the game has opened whose rectangle lies inside the measured space; refreshes the
    /// options of the others from the game's rectangle. An entry whose part is no longer there goes, unless an arrangement is
    /// open (its draft stays until it ends). Tick thread.</summary>
    internal static void SyncGameParts(IReadOnlyList<GameHudPartsPlan.Read> reads, float spaceW, float spaceH, bool scaleReady,
        bool measured = true)
    {
        lock (Gate)
        {
            _gameW = spaceW;
            _gameH = spaceH;
            var usable = GameHudPartsPlan.SpaceUsable(spaceW, spaceH);
            _gameMeasured = usable && measured;
            for (var i = 0; i < reads.Count; i++)
            {
                var read = reads[i];
                if (!GameHudPartsPlan.IsPlayPart(read.Part)) continue;
                var key = GameKeys[(int)read.Part];
                Entries.TryGetValue(key, out var p);
                if (!(usable && read.Seen && GameHudPartsPlan.InSpace(read.Rect, spaceW, spaceH)))
                {
                    if (p != null && _editor == null) RemoveLocked(p);
                    continue;
                }
                var game = read.Rect;
                if (p == null)
                {
                    p = new HudPanel(key, "Game", GameHudPartsPlan.Options(read.Part, game, scaleReady)) { Registered = true, GamePart = read.Part };
                    Entries.Add(key, p);
                }
                else if (!GameHudPartsPlan.SameOptions(p.Options, read.Part, game, scaleReady))
                {
                    p.Options = GameHudPartsPlan.Options(read.Part, game, scaleReady);  // a new record only when it changed
                    if (Changes.TryGetValue(p, out var draft) && draft is { } d) Changes[p] = GameLayout(p.Options, d);
                }
                p.GameRect = game;
                // the saved layout is what the profile's file says (an applied arrangement wrote it there)
                p.Saved = HudLayouts.Read(key) is { } saved ? GameLayout(p.Options, saved) : null;
            }
        }
    }

    /// <summary>The width of the game's UI space in 1080-canvas units as the game reported it with the parts, or null while no read has
    /// given a usable measurement (the default of 1920 is no measurement). The one-time import of an EMF layout waits for it.</summary>
    internal static float? MeasuredGameWidth()
    {
        lock (Gate) return _gameMeasured ? _gameW : null;
    }

    /// <summary>The default rectangle of a line box in its look, once the box has been drawn (null before: its original place is
    /// known only from a frame). A layout of the box is absolute, so one that only scales or hides it needs these offsets.</summary>
    internal static HudPanelOptions? LineBoxOptions(HudAnchor anchor)
    {
        if (!Enum.IsDefined(anchor)) return null;
        lock (Gate) return Entries.TryGetValue(LineKeys[(int)anchor], out var p) && p.Live ? p.Options : null;
    }

    /// <summary>Outcome of saving an imported scale and hidden flag onto a shared line box.</summary>
    internal enum LineBoxLookResult
    {
        Saved = 0,
        NotDrawn = 1,
        HasOverride = 2,
        HasDraft = 3,
        Unavailable = 4,
    }

    /// <summary>Whether an active arrangement currently holds an unsaved draft on any game HUD part.</summary>
    internal static bool HasGamePartDraft
    {
        get
        {
            lock (Gate)
                return Changes.Keys.Any(p => p.GamePart != null && p.Live);
        }
    }

    /// <summary>Saves a scale and a hidden flag for a line box that has been drawn, at the box's own default place, only
    /// when the active profile has no saved override and no active arrangement draft for that box.</summary>
    internal static LineBoxLookResult TrySaveLineBoxLook(HudAnchor anchor, float scale, bool hidden, string? expectedProfile = null)
    {
        if (!Enum.IsDefined(anchor)) return LineBoxLookResult.Unavailable;
        lock (Gate)
        {
            var key = LineKeys[(int)anchor];
            if (!Entries.TryGetValue(key, out var p) || !p.Live) return LineBoxLookResult.NotDrawn;
            if (Changes.ContainsKey(p)) return LineBoxLookResult.HasDraft;
            var layout = HudLayout.Normalize(p.Options, new HudPanelLayout(anchor, p.Options.OffsetX, p.Options.OffsetY, scale, hidden));
            switch (HudLayouts.TryWritePanelIfAbsent(expectedProfile, key, layout))
            {
                case HudLayouts.ImportWriteResult.Written:
                    p.Saved = layout;
                    return LineBoxLookResult.Saved;
                case HudLayouts.ImportWriteResult.ExistingLayout:
                    return LineBoxLookResult.HasOverride;
                default:
                    return LineBoxLookResult.Unavailable;
            }
        }
    }

    /// <summary>Saves a scale and a hidden flag for a line box that has been drawn, at the box's own default place; false when the
    /// box is not known yet, already has a saved override or arrangement draft, or the profile cannot be written.</summary>
    internal static bool SaveLineBoxLook(HudAnchor anchor, float scale, bool hidden) =>
        TrySaveLineBoxLook(anchor, scale, hidden) == LineBoxLookResult.Saved;

    /// <summary>Forgets every game entry and its draft: the profile changed, or Kiln.Ui starts again.</summary>
    internal static void ResetGameParts()
    {
        lock (Gate)
        {
            // The next profile's import must wait for its own canvas measurement.
            _gameMeasured = false;
            foreach (var p in Entries.Values.Where(p => p.GamePart != null).ToArray()) RemoveLocked(p);
        }
    }

    // Plans every game entry with its effective layout into the entries' GameResult and, unless it is empty, snapshots (one per
    // part). The tick and the frame both call it: the plan is a function of the entries, their layouts (a draft while an
    // arrangement is open) and the measured space, so they agree. No allocation: it runs every frame while the parts are wanted.
    private static void ComputeGameLocked(Span<GameSnapshot> snapshots)
    {
        snapshots.Fill(new GameSnapshot(false, false, 0, 0, 1, default));  // no entry: nothing planned, no scale 0
        var inputs = GameInputs;
        inputs.Clear();
        foreach (var p in Entries.Values)
            if (p.GamePart is { } part && p.Live)
                inputs.Add(new(part, p.GameRect, Layout(p), p.Options));
        GameHudPartsPlan.Plan(inputs, _gameW, _gameH, GamePlans);
        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            var plan = GamePlans[(int)input.Part]!.Value;
            Entries[GameKeys[(int)input.Part]].GameResult = plan;
            if (!snapshots.IsEmpty) snapshots[(int)input.Part] = new(true, input.Layout.Hidden, plan.Dx, plan.Dy, plan.Scale, plan.Screen);
        }
        inputs.Clear();  // no options kept alive past the plan
    }

    /// <summary>Plans the parts into <paramref name="snapshots"/>, one per part (the tick's own buffer).</summary>
    internal static void PlanGameParts(Span<GameSnapshot> snapshots)
    {
        lock (Gate) ComputeGameLocked(snapshots);
    }

    /// <summary>Display pixels per UI unit of the last measured frame; 0 before one.</summary>
    internal static float GameUnitPixels()
    {
        lock (Gate) return _viewport.Valid ? _viewport.Height / GameHudPartsPlan.CanvasHeight : 0;
    }

    // Called from Plan with the lock held: the rectangles of the entries in display pixels.
    private static void PlanGameGeometry(UiViewport viewport)
    {
        var any = false;
        foreach (var p in Entries.Values) any |= p.GamePart != null;
        if (!any) return;
        ComputeGameLocked(Span<GameSnapshot>.Empty);
        var ppu = viewport.Valid ? viewport.Height / GameHudPartsPlan.CanvasHeight : 0;
        foreach (var p in Entries.Values)
        {
            if (p.GamePart == null || !p.Live) continue;
            p.Viewport = viewport;
            p.UnitPixels = ppu;
            if (ppu <= 0 || p.GameResult is not { } r)
            {
                p.Geometry = default;
                continue;
            }
            var px = new UiRect(r.Screen.X * ppu, r.Screen.Y * ppu, r.Screen.Width * ppu, r.Screen.Height * ppu);
            var placement = UiPlacement.FromPixels(viewport, px.X, px.Y, px.Width, px.Height);
            p.Geometry = float.IsFinite(placement.Width) && float.IsFinite(placement.Height) && px.Width > 0
                ? new(px, placement, px.Width / p.Options.Width)
                : default;
        }
    }

    /// <summary>The layout after the game's drawing of the part was moved to display pixels (x, y); null before a frame
    /// measured the part.</summary>
    internal static HudPanelLayout? MoveGamePart(HudPanel panel, HudPanelLayout layout, float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) throw new ArgumentException("HUD coordinates must be finite.");
        if (panel.GameResult is not { } r || !(panel.UnitPixels > 0)) return null;
        return GameHudPartsPlan.MoveTo(panel.GameRect, layout, panel.Options.Resizable, r.Under, _gameW, _gameH, x / panel.UnitPixels, y / panel.UnitPixels);
    }
}
