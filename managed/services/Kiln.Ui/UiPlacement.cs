// SPDX-License-Identifier: MIT
// Where a mod's screen or window sits (GitHub issue 146; since 0.2.0-dev.31.11, mod API 0.2.20; docs/kiln/ui.md "Placing
// screens and windows"): UiScreenOptions.Position, MoveTo / Resize applied once on the next frame the screen or window
// draws (ImGuiCond_Always for that frame only), and the opt-in remembered placement (RememberPlacement): Kiln keeps where
// the player left it in ui-placement.json, in the config folder beside keybinds.json (the active profile's configDir,
// else kiln/config), per mod and per screen or window id.
//
// Units, as UiWindowOptions.Position has always had them: a position is a fraction of the viewport (0..1), the window's
// centre by default (a pivot names another point); a size is pixels at UI scale 1. What Kiln places by a position (the
// option, a remembered placement, MoveTo) and every size a mod or the file gives is kept inside the viewport. ImGui applies
// its own minimum size and any size constraints on top (CalcWindowSizeAfterConstraint in Begin).
//
// Precedence per frame: an explicit MoveTo / Resize (Always, that frame only), then the remembered placement, then the
// options (screens and remembering windows whenever they appear, other windows on first use; an AutoResize window's size
// on first use). A window the player can't move or resize (UiWindowOptions.Movable / Resizable off, 0.2.0-dev.33.25) takes
// that half from the mod each time it appears (its last MoveTo / Resize, else its options), never from ImGui or the file, and
// the file keeps that half as it was. Settings' "Clear UI placement" (UiPlacements.RemoveMod + UiEngine.ClearPlacementOfMod) sends a mod's
// remembering screens and windows, open or closed, back to their options (a window without a Position: the viewport's
// centre) on the next frame each draws, and holds the save until the player moves or resizes one. Pivot placement and
// that hold also read kiln.ui's optional window_state to skip hidden measurement frames and yield to a player drag or
// resize.
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>Where a Kiln screen or window was drawn last (<see cref="UiScreen.Placement"/>, <see cref="UiWindow.Placement"/>).
/// Positions are fractions of the viewport (0 = the left or top edge, 1 = the right or bottom edge); sizes are pixels at UI
/// scale 1, the units of <see cref="UiScreenOptions.Width"/>. Since 0.2.0-dev.31.11, mod API 0.2.20.</summary>
/// <remarks>Hand it to <see cref="UiScreen.MoveTo"/> / <see cref="UiWindow.MoveTo"/> of another screen to place that one
/// beside it: <c>MoveTo(p.Right, p.Y, pivotX: 0)</c> puts the other one's left edge on this one's right edge.</remarks>
public readonly record struct UiPlacement
{
    /// <summary>The centre, as a fraction of the viewport's width.</summary>
    public float X { get; init; }
    /// <summary>The centre, as a fraction of the viewport's height.</summary>
    public float Y { get; init; }
    /// <summary>The width in pixels at UI scale 1.</summary>
    public float Width { get; init; }
    /// <summary>The height in pixels at UI scale 1.</summary>
    public float Height { get; init; }
    /// <summary>The left edge, as a fraction of the viewport's width.</summary>
    public float Left { get; init; }
    /// <summary>The top edge, as a fraction of the viewport's height.</summary>
    public float Top { get; init; }
    /// <summary>The right edge, as a fraction of the viewport's width.</summary>
    public float Right { get; init; }
    /// <summary>The bottom edge, as a fraction of the viewport's height.</summary>
    public float Bottom { get; init; }

    internal static UiPlacement FromPixels(in UiViewport vp, float x, float y, float w, float h)
    {
        var s = vp.SafeScale;
        return new UiPlacement
        {
            X = (x + w / 2) / vp.Width,
            Y = (y + h / 2) / vp.Height,
            Width = w / s,
            Height = h / s,
            Left = x / vp.Width,
            Top = y / vp.Height,
            Right = (x + w) / vp.Width,
            Bottom = (y + h) / vp.Height,
        };
    }
}

/// <summary>
/// What Kiln keeps for a window that remembers its placement (<see cref="UiWindow.RememberedPlacement"/>, since 0.2.0-dev.33.3): the
/// window's point (<see cref="PivotX"/>, <see cref="PivotY"/>) at (<see cref="X"/>, <see cref="Y"/>). Positions are fractions of
/// the viewport (0 = the left or top edge, 1 = the right or bottom edge), the pivot fractions of the window (0.5, 0.5 = its
/// centre, as every placement an older Kiln remembered; 0, 0 = its top left corner, <see cref="UiWindowOptions.RememberPivot"/>),
/// the size pixels at UI scale 1. Read from ui-placement.json, not from a drawn frame: it needs no viewport and is there before
/// the window's first frame, also for a window made with <see cref="UiWindowOptions.StartOpen"/> false.
/// </summary>
/// <param name="X">The pivot point, as a fraction of the viewport's width.</param>
/// <param name="Y">The pivot point, as a fraction of the viewport's height.</param>
/// <param name="PivotX">The remembered point of the window, as a fraction of its width (0.5 = the centre).</param>
/// <param name="PivotY">The remembered point of the window, as a fraction of its height (0.5 = the centre).</param>
/// <param name="Width">The width it had, in pixels at UI scale 1 (an <see cref="UiWindowOptions.AutoResize"/> window is not
/// given it back: it follows its contents).</param>
/// <param name="Height">The height it had, in pixels at UI scale 1.</param>
/// <remarks>Hand it to <see cref="UiWindow.MoveTo"/> (<c>MoveTo(p.X, p.Y, p.PivotX, p.PivotY)</c>) to put another window
/// there. Since 0.2.0-dev.33.3.</remarks>
public sealed record SavedWindowPlacement(float X, float Y, float PivotX, float PivotY, float Width, float Height)
{
    /// <summary>A short description for logs and tooltips, never null or empty ("Saved placement: centre at 50%, 40%, 640 x 480").</summary>
    public string DisplayName =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"Saved placement: {PointName(PivotX, PivotY)} at {X * 100:0.#}%, {Y * 100:0.#}%, {Width:0.#} x {Height:0.#}");

    private static string PointName(float px, float py) => (px, py) switch
    {
        (0.5f, 0.5f) => "centre",
        (0f, 0f) => "top left corner",
        (1f, 0f) => "top right corner",
        (0f, 1f) => "bottom left corner",
        (1f, 1f) => "bottom right corner",
        _ => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"point {px:0.##}, {py:0.##}"),
    };
}

/// <summary>The overlay's display this frame: pixels and the UI scale.</summary>
internal readonly record struct UiViewport(float Width, float Height, float Scale)
{
    public static UiViewport Of(UiDraw ui) => new(ui.Width, ui.Height, ui.Scale);

    public bool Valid => Width > 0 && Height > 0 && float.IsFinite(Width) && float.IsFinite(Height);

    /// <summary>The scale to divide by (a frame without one: 1).</summary>
    public float SafeScale => Scale > 0 && float.IsFinite(Scale) ? Scale : 1;
}

/// <summary>What Kiln asks of ImGui before a screen's or window's Begin: SetNextWindowSize, then SetNextWindowPos.</summary>
internal readonly record struct UiPlan(
    bool HasSize, float W, float H, uint SizeCond,
    bool HasPos, float X, float Y, uint PosCond, float PivotX, float PivotY)
{
    public const uint Always = 1, FirstUseEver = 4, Appearing = 8;

    public void Apply(UiDraw ui)
    {
        if (HasSize) ui.NextWindowSize(W, H, SizeCond);
        if (HasPos) ui.NextWindowPos(X, Y, PosCond, PivotX, PivotY);
    }

    public UiPlan WithSize(float w, float h, uint cond) => this with { HasSize = true, W = w, H = h, SizeCond = cond };

    public UiPlan WithPos(float x, float y, uint cond, float px = 0.5f, float py = 0.5f) =>
        this with { HasPos = true, X = x, Y = y, PosCond = cond, PivotX = px, PivotY = py };
}

/// <summary>The placement state of one <see cref="UiScreen"/> or <see cref="UiWindow"/>: the calls waiting for the next frame
/// (any thread), what was drawn last (render thread), the remembered placement's key.</summary>
internal sealed class UiPlacer
{
    private readonly object _lock = new();
    private (float X, float Y, float Px, float Py)? _move;
    private (float W, float H)? _size;
    // the mod's last MoveTo / Resize, applied or not: a window the player can't move / resize takes them again when it appears
    private (float X, float Y, float Px, float Py)? _modMove;
    private (float W, float H)? _modSize;
    private UiPlacement? _placement;
    private bool _appearing = true;
    // "Clear UI placement" cleared this window's or screen's remembered placement (ClearRemembered, open or closed):
    // _resetting puts it back at its options' place and size on the next frame it draws (Always); _holdSave keeps Drawn from
    // remembering it again until the player moves or resizes it (_holdArming records the baseline on the first visible
    // frame after the snap-back, and again after a one-time correction into the viewport; _holdBaseline is that rect).
    private bool _resetting, _holdSave, _holdArming;
    private (float X, float Y, float W, float H)? _holdBaseline;
    // a window of Kiln's own that sizes itself for what it shows (Fit) until the player gives it a size: the size it asked for,
    // and that the next frame draws it
    private (float W, float H)? _fit;
    private bool _fitArming;
    // render thread only: the rect drawn last, in pixels
    private (float X, float Y, float W, float H)? _last;
    // Begin may accept content on a hidden measurement frame. Wait for a visible outer rect before clamping.
    private enum ClampPhase { None, Measuring, Ready }
    private ClampPhase _clamp;
    internal bool ClampReady => _clamp == ClampPhase.Ready;
    private const uint WindowHidden = 8; // KILN_UI_WINDOW_STATE_HIDDEN in kiln_ui.h

    // the layout stamp of the entry this placer planned from last (UiPlacements.Apply): another one means a layout was called
    // up since, and the window is placed again in its next frame. Nothing drawn before that frame is remembered.
    private int _layoutStamp;

    /// <summary>The owning mod's id (Kiln's own: "kiln").</summary>
    public string Mod { get; }
    /// <summary>The remembered placement's id; null when the screen or window does not remember.</summary>
    public string? Id { get; }
    public bool IsWindow { get; }
    /// <summary>The window's point that is remembered and restored (<see cref="UiWindowOptions.RememberPivot"/>); null: the
    /// centre, as before 0.2.0-dev.33.3.</summary>
    public (float X, float Y)? RememberPivot { get; }

    private UiPlacer(string mod, string? id, bool window, (float X, float Y)? pivot)
    {
        Mod = mod;
        Id = id;
        IsWindow = window;
        RememberPivot = pivot;
        if (id != null) UiPlacements.EnsureLoaded();  // on the creating thread, never the render thread's first frame
    }

    /// <param name="filedAsKilns">33.x kept this mod's window or screen under "kiln" (<see cref="ModContext.FiledAsKilns"/>):
    /// what the player's file has there is this one's when it has none of its own (<see cref="UiPlacements.GoOnFromKilns"/>).</param>
    public static UiPlacer For(ModContext? owner, bool remember, string? placementId, Func<string> title, bool window,
        (float X, float Y)? rememberPivot = null, bool filedAsKilns = false)
    {
        string? id = null;
        if (remember)
        {
            id = placementId ?? title();
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("RememberPlacement needs a PlacementId or a title to remember the placement under", nameof(placementId));
        }
        var placer = new UiPlacer(owner?.Info.Id ?? "kiln", id, window, rememberPivot);
        if (filedAsKilns && owner is not null && id is not null) UiPlacements.GoOnFromKilns(owner.Info.Id, window, id);
        return placer;
    }

    /// <summary>A pivot option is two fractions of the window, 0 to 1 each (<see cref="UiWindowOptions.FirstUsePivot"/>,
    /// <see cref="UiWindowOptions.RememberPivot"/>).</summary>
    public static void CheckPivot((float X, float Y)? pivot, string name)
    {
        if (pivot is not { } p) return;
        if (!(p.X is >= 0 and <= 1) || !(p.Y is >= 0 and <= 1))
            throw new ArgumentOutOfRangeException(name, pivot, "two fractions of the window, 0 (left, top) to 1 (right, bottom)");
    }

    /// <summary>What ui-placement.json holds for this window now (any thread; under the store's lock, no viewport needed):
    /// the remembered point and its pivot, the size at UI scale 1. Null when it does not remember or nothing is remembered.</summary>
    public SavedWindowPlacement? Saved
    {
        get
        {
            if (Id is not { } id || UiPlacements.Get(Mod, IsWindow, id) is not { } e) return null;
            return e.Anchor is { } a
                ? new SavedWindowPlacement(a.X, a.Y, a.PivotX, a.PivotY, e.Width, e.Height)
                : new SavedWindowPlacement(e.X, e.Y, 0.5f, 0.5f, e.Width, e.Height);
        }
    }

    public UiPlacement? Placement
    {
        get { lock (_lock) return _placement; }
    }

    public void Move(float x, float y, float pivotX, float pivotY)
    {
        CheckMove(x, y, pivotX, pivotY);
        lock (_lock) _move = _modMove = (x, y, pivotX, pivotY);
    }

    public void Resize(float width, float height)
    {
        CheckSize(width, height);
        lock (_lock) _size = _modSize = (width, height);
    }

    // Reading the size for Fit must leave a pending layout change for the next frame.
    private UiPlacements.Entry? Remembered => Id is { } id ? UiPlacements.Get(Mod, IsWindow, id) : null;

    /// <summary>The player gave this window its size: it is not Kiln's to change (<see cref="Fit"/>).</summary>
    internal bool SizedByPlayer => Remembered is { Fitted: false };

    /// <summary>Resizes a window of Kiln's for what it shows, around its middle. The file knows it as Kiln's size, also when the player
    /// only moves the window: <see cref="SizedByPlayer"/> stays false until they resize it. Any thread.</summary>
    internal void Fit(float width, float height)
    {
        CheckSize(width, height);
        var middle = Remembered;
        lock (_lock)
        {
            _size = (width, height);
            if (middle is { } m) _move ??= (m.X, m.Y, 0.5f, 0.5f);
            _fitArming = true;
        }
    }

    public static void CheckMove(float x, float y, float pivotX, float pivotY)
    {
        if (!float.IsFinite(x)) throw new ArgumentOutOfRangeException(nameof(x), x, "a fraction of the viewport (a finite number)");
        if (!float.IsFinite(y)) throw new ArgumentOutOfRangeException(nameof(y), y, "a fraction of the viewport (a finite number)");
        if (!(pivotX is >= 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(pivotX), pivotX, "0 (left) to 1 (right)");
        if (!(pivotY is >= 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(pivotY), pivotY, "0 (top) to 1 (bottom)");
    }

    public static void CheckSize(float width, float height)
    {
        if (!(float.IsFinite(width) && width > 0)) throw new ArgumentOutOfRangeException(nameof(width), width, "pixels at UI scale 1, more than 0");
        if (!(float.IsFinite(height) && height > 0)) throw new ArgumentOutOfRangeException(nameof(height), height, "pixels at UI scale 1, more than 0");
    }

    /// <summary>The screen or window opened (any thread): the next frame is its first.</summary>
    public void Opened()
    {
        lock (_lock)
        {
            _appearing = true;
            Opens++;
        }
    }

    /// <summary>The mod's remembered placements were cleared (Settings' "Clear UI placement"): the next frame this window or
    /// screen draws (now when it is open, its next open when it is closed) puts it back at its options' place and size
    /// (Always, that frame only; a window without a Position: the viewport's centre), and it is not remembered again until
    /// the player moves or resizes it (Drawn holds the save, so the redraw behind the settings menu does not put the cleared
    /// place straight back, and a closed one is not pinned by imgui.ini's place either). Any thread.</summary>
    internal void ClearRemembered()
    {
        lock (_lock)
        {
            _resetting = true;
            _holdSave = true;
            _holdArming = true;
            _holdBaseline = null;
        }
    }

    /// <summary>A <see cref="Move"/> waits for the next frame (any thread; window docking: the window leads its group).</summary>
    public bool MovePending
    {
        get { lock (_lock) return _move != null; }
    }

    /// <summary>The rect drawn last, in pixels (render thread); null before the first frame.</summary>
    internal (float X, float Y, float W, float H)? Last => _last;

    /// <summary>How many times it opened (the test kit's frames: a reopen is a frame where it appears).</summary>
    internal long Opens { get; private set; }

    private ((float X, float Y, float Px, float Py)? Move, (float W, float H)? Size, bool Appearing, bool Resetting) Take()
    {
        lock (_lock)
        {
            var r = (_move, _size, _appearing, _resetting);
            _move = null;
            _size = null;
            _appearing = false;
            _resetting = false;
            return r;
        }
    }

    /// <summary>The remembered placement as this frame plans with it. <paramref name="replace"/>: a layout changed it since the
    /// last frame, so it is put in place now although the window is open. An entry a layout took away puts the window back at
    /// its options' place (<paramref name="resetting"/>), as "Clear UI placement" does.</summary>
    private UiPlacements.Entry? TakeRemembered(ref bool resetting, out bool replace)
    {
        replace = false;
        if (Id is not { } id) return null;
        var entry = UiPlacements.Get(Mod, IsWindow, id, out var stamp);
        if (stamp == _layoutStamp) return entry;
        _layoutStamp = stamp;
        lock (_lock)
        {
            // Follow the restored window's size on its first visible frame. An old fitted size
            // must not turn a player's restored size back into one chosen by Kiln.
            _fit = null;
            if (_size is null) _fitArming = entry is { Fitted: true };
        }
        if (entry is null)
        {
            ClearRemembered();
            lock (_lock) _resetting = false;  // done in this frame
            resetting = true;
            return null;
        }
        lock (_lock)
        {
            _resetting = _holdSave = _holdArming = false;
            _holdBaseline = null;
        }
        resetting = false;
        replace = true;
        return entry;
    }

    /// <summary>A screen's frame (not a full-screen one): its options' size (at most the viewport) and place whenever it appears
    /// (as before 0.2.0-dev.31.11 when nothing new is used), the remembered placement over them, the waiting calls over both.</summary>
    public UiPlan PlanScreen(in UiViewport vp, UiScreenOptions o)
    {
        var (move, size, appearing, resetting) = Take();
        var s = vp.Scale;
        var plan = default(UiPlan);
        var remembered = TakeRemembered(ref resetting, out var replace);
        var cond = resetting || replace ? UiPlan.Always : UiPlan.Appearing;
        // the options' size kept inside the viewport too (0.2.0-dev.32.9): a screen sized for 1080p at a 150 % Kiln size, or on
        // a small display, no longer runs off its edges (its content lays out in the room it gets)
        var (bw, bh) = ClampSize(vp, o.Width * s, o.Height * s);
        if (remembered is { } r && o.Resizable) (bw, bh) = ClampSize(vp, r.Width * s, r.Height * s);
        // "Clear UI placement" while it was open: back to the options' place and size now (Always, this frame only)
        // (a layout that was called up: its place and size, the same way)
        plan = plan.WithSize(bw, bh, cond);
        if (size is { } z)
        {
            var (w, h) = ClampSize(vp, z.W * s, z.H * s);
            plan = plan.WithSize(w, h, UiPlan.Always);
        }
        var effective = size is null && !appearing && _last is { } l ? (l.W, l.H) : (plan.W, plan.H);
        (float X, float Y)? at = remembered is { } rr ? (rr.X, rr.Y) : o.Position;
        if (at is { } a && float.IsFinite(a.X) && float.IsFinite(a.Y))
        {
            var (x, y) = ClampAnchor(vp, a.X * vp.Width, a.Y * vp.Height, 0.5f, 0.5f, (plan.W, plan.H));
            plan = plan.WithPos(x, y, cond);
        }
        else plan = plan.WithPos(vp.Width / 2, vp.Height / 2, cond);
        return Explicit(plan, vp, move, size, appearing, effective);
    }

    // Beginning at 0 x 0 would spend FirstUseEver / Appearing and any queued calls without placing the pivot.
    internal bool WaitForViewport(in UiViewport vp, UiWindowOptions o) =>
        !vp.Valid && (Id != null && RememberPivot != null || o.Position != null && o.FirstUsePivot != null || !o.Movable);

    /// <summary>A window's frame: its options (a window that does not remember: FirstUseEver, as before; a remembering one:
    /// whenever it appears, so a cleared one is not pinned by imgui.ini; an AutoResize window's size: FirstUseEver), the
    /// remembered placement whenever it appears, the waiting calls over all of them. A half the player can't change
    /// (<see cref="UiWindowOptions.Movable"/>, <see cref="UiWindowOptions.Resizable"/>) is the mod's whenever it appears.</summary>
    public UiPlan PlanWindow(in UiViewport vp, UiWindowOptions o, bool playerPlacing = false)
    {
        var (move, size, appearing, resetting) = Take();
        var remembered = TakeRemembered(ref resetting, out var replace);
        // what the player can't change comes from the mod each time the window appears (over ImGui's saved place in imgui.ini
        // too): its last MoveTo / Resize, else its options; a remembered one is the player's from before the lock and is left
        // out. An AutoResize window's size is its content's either way. Always on its first frame: ImGui's Appearing needs a
        // frame without the window, which a Hide + Show or a mod reload between two frames does not give. Always after "Clear
        // UI placement" too: a resize from the left or top edge (a Resizable window) may have moved it.
        bool lockedPlace = !o.Movable, lockedSize = !o.Resizable && !o.AutoResize;
        var lockedCond = appearing || resetting ? UiPlan.Always : UiPlan.Appearing;
        (float X, float Y, float Px, float Py)? modMove;
        (float W, float H)? modSize;
        lock (_lock) (modMove, modSize) = (_modMove, _modSize);
        var s = vp.Scale;
        var plan = default(UiPlan);
        // a pending clamp waits for a frame that knows the size (a new appearance decides again)
        if (appearing) _clamp = ClampPhase.None;
        // a remembering window's options size applies whenever it appears (not FirstUseEver: imgui.ini already holds this
        // window's id, so FirstUseEver would be skipped and a cleared window would reopen at the size it was left at);
        // "Clear UI placement" forces the options' size back on its next frame (Always). An AutoResize window's size is its
        // content's: its options' size stays a first-use hint (FirstUseEver), never forced back on an appearance or a clear
        // (that would flash it at the options' size for a frame, and move a centre-pivot window by half the difference)
        // a locked size without Width or Height: (0, 0), ImGui fits it to the contents (over a size in imgui.ini)
        if (o.Width > 0 || o.Height > 0 || lockedSize) plan = plan.WithSize(o.Width * s, o.Height * s,
            lockedSize ? lockedCond : resetting && !o.AutoResize ? UiPlan.Always : (Id is null || o.AutoResize) ? UiPlan.FirstUseEver : UiPlan.Appearing);
        (float W, float H)? known = _last is { } l ? (l.W, l.H) : plan.HasSize && o.Width > 0 && o.Height > 0 ? (plan.W, plan.H) : null;
        var ownSize = lockedSize ? modSize : remembered is { } saved && !o.AutoResize ? (saved.Width, saved.Height) : null;
        if (ownSize is { } own)
        {
            known = ClampSize(vp, own.W * s, own.H * s);
            plan = plan.WithSize(known.Value.W, known.Value.H, lockedSize ? lockedCond : replace ? UiPlan.Always : UiPlan.Appearing);
        }
        if (size is { } z)
        {
            known = ClampSize(vp, z.W * s, z.H * s);
            plan = plan.WithSize(known.Value.W, known.Value.H, UiPlan.Always);
        }

        // A previous content size can be wrong in either direction. Place the requested point first and
        // use the actual outer rect for the one-time correction, even on a reopen or after a scale change.
        var at = lockedPlace ? null : remembered;
        var firstPivot = at is null && o.Position != null && o.FirstUsePivot != null;
        // a locked place is moved inside the viewport once its size is known too: the player can't drag it back
        var pivotPlacement = lockedPlace || at != null && RememberPivot != null || firstPivot;
        if (pivotPlacement && o.AutoResize && size is null) known = null;
        if (appearing && pivotPlacement && (lockedPlace || at != null || Id != null || _last is null))
            _clamp = ClampPhase.Measuring;
        // a layout may come from another display: a window whose size is not known yet (sized by its contents, not drawn so far)
        // is moved inside the viewport once it is
        else if (replace && at != null && (pivotPlacement || known is null))
            _clamp = ClampPhase.Measuring;

        if (lockedPlace)
        {
            var (ax, ay, px, py) = modMove ?? (o.Position is { } lp
                ? (lp.X, lp.Y, o.FirstUsePivot?.X ?? 0.5f, o.FirstUsePivot?.Y ?? 0.5f)
                : (0.5f, 0.5f, 0.5f, 0.5f));
            var (x, y) = ClampAnchor(vp, ax * vp.Width, ay * vp.Height, px, py, known);
            plan = plan.WithPos(x, y, lockedCond, px, py);
        }
        else if (at is { } r)
        {
            var (ax, ay, px, py) = AnchorOf(r, RememberPivot, vp);
            var x = ax * vp.Width;
            var y = ay * vp.Height;
            if (RememberPivot != null)
            {
                x = RestorePixel(x, vp.Width);
                y = RestorePixel(y, vp.Height);
            }
            (x, y) = ClampAnchor(vp, x, y, px, py, known);
            plan = plan.WithPos(x, y, replace ? UiPlan.Always : UiPlan.Appearing, px, py);
        }
        else if (o.Position is { } p)
        {
            if (o.FirstUsePivot is { } fp)
            {
                // Remembering windows use their mod and placement ID, independent of ImGui's creation-order settings.
                var (x, y) = ClampAnchor(vp, p.X * vp.Width, p.Y * vp.Height, fp.X, fp.Y, known);
                plan = plan.WithPos(x, y, resetting ? UiPlan.Always : Id is null ? UiPlan.FirstUseEver : UiPlan.Appearing, fp.X, fp.Y);
            }
            // as the size above: a remembering window's options place applies on appearance, so a cleared window reopens at
            // its options' place instead of the spot imgui.ini last saved it at (FirstUseEver would be skipped there);
            // "Clear UI placement" forces the options' place back on its next frame (Always)
            else plan = plan.WithPos(p.X * vp.Width, p.Y * vp.Height, resetting ? UiPlan.Always : Id is null ? UiPlan.FirstUseEver : UiPlan.Appearing);
        }
        // "Clear UI placement" on a window without a Position: imgui.ini would keep the spot the player dragged it to, so it
        // goes to Kiln's default instead, the viewport's centre (as a screen without one), on its next frame (Always)
        else if (resetting && Id is not null)
            plan = plan.WithPos(vp.Width / 2, vp.Height / 2, UiPlan.Always, 0.5f, 0.5f);
        var effective = size is null && !appearing && _last is { } last ? (last.W, last.H) : known;
        if (ClampReady && _last is { } drawn && vp.Valid)
        {
            // the first frame after a pivot placement whose size was a guess: ImGui has the real size now. Moved back inside
            // the viewport once (never again while it stays open: the player may drag it where they like); a MoveTo or
            // Resize of the mod's own in this frame wins
            _clamp = ClampPhase.None;
            var (cx, cy) = ClampAnchor(vp, drawn.X, drawn.Y, 0, 0, (drawn.W, drawn.H));
            if (!playerPlacing && move is null && size is null && (MathF.Abs(cx - drawn.X) >= 0.5f || MathF.Abs(cy - drawn.Y) >= 0.5f))
                plan = plan.WithPos(cx, cy, UiPlan.Always, 0, 0);
        }
        return Explicit(plan, vp, move, size, appearing, effective);
    }

    // ImGui truncates positions. Undo the file's six-decimal rounding error at pixel boundaries, e.g.
    // 100 / 1920 saved as 0.052083 otherwise comes back at 99.99936 and lands on pixel 99.
    private static float RestorePixel(float pixel, float extent)
    {
        var nearest = MathF.Round(pixel);
        return MathF.Abs(pixel - nearest) <= extent * 0.000001f ? nearest : pixel;
    }

    /// <summary>Where to put a remembered window: the point <paramref name="pivot"/> of it (null: the centre, as before 0.2.0-dev.33.3) at
    /// a fraction of the viewport. An entry kept for another point (the centre an older Kiln wrote, or another pivot) is
    /// converted through its size at UI scale 1 on a valid viewport; without one, the centre.</summary>
    internal static (float X, float Y, float Px, float Py) AnchorOf(UiPlacements.Entry r, (float X, float Y)? pivot, in UiViewport vp)
    {
        if (pivot is not { } q) return (r.X, r.Y, 0.5f, 0.5f);
        if (r.Anchor is { } a && a.PivotX == q.X && a.PivotY == q.Y) return (a.X, a.Y, q.X, q.Y);
        if (!vp.Valid) return (r.X, r.Y, 0.5f, 0.5f);
        var s = vp.SafeScale;
        float w = r.Width * s, h = r.Height * s;
        // the window's top left corner in pixels from what is known, then the asked point of it
        var (left, top) = r.Anchor is { } b
            ? (b.X * vp.Width - b.PivotX * w, b.Y * vp.Height - b.PivotY * h)
            : (r.X * vp.Width - w / 2, r.Y * vp.Height - h / 2);
        return ((left + q.X * w) / vp.Width, (top + q.Y * h) / vp.Height, q.X, q.Y);
    }

    // The calls a mod made since the last frame, over the plan: a move places its pivot point (the whole window kept inside
    // the viewport when its size is known); a resize alone keeps the window's top left corner, moved back in if needed.
    private UiPlan Explicit(UiPlan plan, in UiViewport vp, (float X, float Y, float Px, float Py)? move, (float W, float H)? size,
        bool appearing, (float W, float H)? effective)
    {
        if (move is { } m)
        {
            var (x, y) = ClampAnchor(vp, m.X * vp.Width, m.Y * vp.Height, m.Px, m.Py, effective);
            return plan.WithPos(x, y, UiPlan.Always, m.Px, m.Py);
        }
        if (size is not null && !appearing && _last is { } l)
        {
            var (x, y) = ClampAnchor(vp, l.X, l.Y, 0, 0, (plan.W, plan.H));
            return plan.WithPos(x, y, UiPlan.Always, 0, 0);
        }
        return plan;
    }

    /// <summary>After Begin (render thread): where ImGui drew it (pixels, <see cref="UiDraw.WindowRect"/>). A frame whose
    /// window was not visible (collapsed, hidden) or has no rect keeps the last one. A remembering screen or window keeps
    /// the rect in ui-placement.json when it moved by half a pixel or more. <paramref name="keepPosition"/>: the place came
    /// from a dock (window docking), not the player or the mod: only the size is remembered, the remembered position stays
    /// (nothing is written while nothing is remembered yet). <paramref name="autoResize"/>: the window sizes itself to its
    /// content (<see cref="UiWindowOptions.AutoResize"/>), so only a move ends the hold after "Clear UI placement".
    /// <paramref name="movable"/> / <paramref name="resizable"/> false (a window's options): the player can't change that half,
    /// so what the file holds of it stays as it is; both false: nothing is written.</summary>
    public void Drawn(in UiViewport vp, float x, float y, float w, float h, bool visible, bool keepPosition = false, bool autoResize = false,
        bool movable = true, bool resizable = true)
    {
        if (!visible || !vp.Valid || !(w > 0 && h > 0) || !float.IsFinite(x + y + w + h)) return;
        bool arming;
        lock (_lock) arming = _holdSave && _holdArming;
        // the hold's baseline is the rect the player sees: never a hidden measurement frame's (an appearing AutoResize window
        // is placed by its pivot only once ImGui knows its size)
        if (_clamp == ClampPhase.Measuring || (_last is null && RememberPivot != null) || arming)
        {
            // Current root, before the mod's body opens any children. Older UIs have no hidden bit.
            if (UiNative.ReadWindowState("") is { } state && (state.Flags & WindowHidden) != 0) return;
            if (_clamp == ClampPhase.Measuring) _clamp = ClampPhase.Ready;
        }
        _last = (x, y, w, h);
        var p = UiPlacement.FromPixels(vp, x, y, w, h);
        bool fitted;
        lock (_lock)
        {
            _placement = p;
            // the mod's calls were taken by this frame's plan
            if (_fitArming && _size is null) (_fit, _fitArming) = ((w, h), false);
            fitted = _fit is { } f && MathF.Abs(w - f.W) < 0.5f && MathF.Abs(h - f.H) < 0.5f;
        }
        if (Id is not { } id) return;
        // "Clear UI placement": the first visible frame after the snap-back records the baseline it went back to (again on the
        // frame after, when a one-time correction into the viewport may still move it: ClampPhase.Ready), and nothing is
        // remembered again until the player moves or resizes it away from that baseline (the redraw behind the settings menu
        // must not put the cleared place straight back). An AutoResize window's size follows its content, not the player:
        // only its place counts. Once moved, it is remembered from there as usual.
        bool skipSave = false;
        lock (_lock)
        {
            if (_holdSave)
            {
                if (_holdArming)
                {
                    if (_clamp != ClampPhase.Ready) _holdArming = false;
                    _holdBaseline = (x, y, w, h);
                    skipSave = true;
                }
                else if (_holdBaseline is { } b &&
                         MathF.Abs(x - b.X) < 0.5f && MathF.Abs(y - b.Y) < 0.5f &&
                         (autoResize || (MathF.Abs(w - b.W) < 0.5f && MathF.Abs(h - b.H) < 0.5f)))
                    skipSave = true;  // still where it snapped back to: the player has not touched it
                else
                    _holdSave = false;  // moved or resized: remember from here on
            }
        }
        if (skipSave || !movable && !resizable) return;
        var s = vp.SafeScale;
        var old = UiPlacements.Get(Mod, IsWindow, id, out var stamp);
        // a layout was called up since this frame was planned: what was drawn is the arrangement before it
        if (stamp != _layoutStamp) return;
        // the remembered point of the window (RememberPivot, 33.x): its pivot where it was drawn; the centre is written too
        (float X, float Y, float PivotX, float PivotY)? anchor = RememberPivot is { } q
            ? ((x + q.X * w) / vp.Width, (y + q.Y * h) / vp.Height, q.X, q.Y)
            : null;
        if (keepPosition)
        {
            if (old is not { } kept) return;
            p = p with { X = kept.X, Y = kept.Y };
            anchor = kept.Anchor;
        }
        // a locked half is left as the file has it: the player's from before the lock, for when the mod unlocks the window
        // (nothing remembered yet: written as drawn)
        if (old is { } was)
        {
            if (!movable) (p, anchor) = (p with { X = was.X, Y = was.Y }, was.Anchor);
            if (!resizable) p = p with { Width = was.Width, Height = was.Height };
        }
        if (old is { } o &&
            MathF.Abs(o.X - p.X) * vp.Width < 0.5f && MathF.Abs(o.Y - p.Y) * vp.Height < 0.5f &&
            MathF.Abs(o.Width - p.Width) * s < 0.5f && MathF.Abs(o.Height - p.Height) * s < 0.5f &&
            o.Fitted == fitted && SameAnchor(o.Anchor, anchor, vp)) return;
        UiPlacements.Put(Mod, IsWindow, id, new UiPlacements.Entry(p.X, p.Y, p.Width, p.Height) { Anchor = anchor, Fitted = fitted }, stamp);
    }

    // the same remembered point within half a pixel (and the same pivot), or neither has one
    private static bool SameAnchor((float X, float Y, float PivotX, float PivotY)? a, (float X, float Y, float PivotX, float PivotY)? b, in UiViewport vp) =>
        (a, b) switch
        {
            (null, null) => true,
            ({ } m, { } n) => m.PivotX == n.PivotX && m.PivotY == n.PivotY &&
                              MathF.Abs(m.X - n.X) * vp.Width < 0.5f && MathF.Abs(m.Y - n.Y) * vp.Height < 0.5f,
            _ => false,
        };

    internal static (float W, float H) ClampSize(in UiViewport vp, float w, float h) =>
        (vp.Valid ? MathF.Min(w, vp.Width) : w, vp.Valid ? MathF.Min(h, vp.Height) : h);

    /// <summary>The pivot point <paramref name="x"/>, <paramref name="y"/> moved so the whole rect of <paramref name="size"/>
    /// is inside the viewport (a rect bigger than it: its top left corner at 0); without a size, the point itself.</summary>
    internal static (float X, float Y) ClampAnchor(in UiViewport vp, float x, float y, float px, float py, (float W, float H)? size)
    {
        if (!vp.Valid) return (x, y);
        if (size is not { } z || !(z.W > 0 && z.H > 0)) return (Math.Clamp(x, 0, vp.Width), Math.Clamp(y, 0, vp.Height));
        var left = Math.Clamp(x - px * z.W, 0, MathF.Max(0, vp.Width - z.W));
        var top = Math.Clamp(y - py * z.H, 0, MathF.Max(0, vp.Height - z.H));
        return (left + px * z.W, top + py * z.H);
    }
}

/// <summary>ui-placement.json: the placements of remembering screens and windows, per mod and id, in the config folder
/// beside keybinds.json. Read once (on the thread that creates the first remembering screen or window), written on a
/// worker a moment after a change and at once when a mod unloads (a whole new file put in place, so a crash mid-write
/// leaves the old one; a write that fails is tried again by the next flush). A mod's form in Settings can clear what Kiln
/// remembers for it (<see cref="RemoveMod"/>, after asking; <see cref="HasEntries"/> says whether there is anything to
/// clear). A file that is no JSON is kept aside as
/// ui-placement.json.bad with a warning; an entry that is no placement is skipped. A file of a newer format (a newer
/// Kiln's, a higher version) is read for what this one understands and never written over that start.</summary>
internal static class UiPlacements
{
    internal const string FileName = "ui-placement.json";

    /// <summary>The file's format ("version"); a file with a higher one is a newer Kiln's (the player went back).</summary>
    internal const int FormatVersion = 1;

    /// <summary>One remembered placement: the centre as fractions of the viewport, the size in pixels at UI scale 1, and
    /// (since 0.2.0-dev.33.3, <see cref="UiWindowOptions.RememberPivot"/>) the remembered point of the window: its pivot (fractions of
    /// the window) at a position (fractions of the viewport). The centre is always written too, so a Kiln that does not know
    /// the anchor still reads the same place.</summary>
    internal readonly record struct Entry(float X, float Y, float Width, float Height)
    {
        /// <summary>The window's point (<c>PivotX</c>, <c>PivotY</c>) at (<c>X</c>, <c>Y</c>); null: only the centre is known.</summary>
        public (float X, float Y, float PivotX, float PivotY)? Anchor { get; init; }

        /// <summary>33.x kept this window or screen under "kiln", and that entry is still in the file (<see cref="GoOnFromKilns"/>):
        /// clearing the mod's placements clears it too, or the cleared place would be back at the next start.</summary>
        public bool AlsoKilns { get; init; }

        /// <summary>The size is the one Kiln gave its own window for its contents, not the player's (<see cref="UiPlacer.Fit"/>).</summary>
        public bool Fitted { get; init; }
    }

    private static readonly object Lock = new();
    private static readonly object WriteLock = new();
    private static Dictionary<(string Mod, bool Window, string Id), Entry> _entries = [];
    private static string? _path;
    private static bool _loaded, _dirty, _scheduled;
    // what a layout changed this start (Apply), each with the number of its change: a placer sees that its entry is another one
    private static readonly Dictionary<(string Mod, bool Window, string Id), int> Stamps = [];
    private static int _stamp;
    // changes of a profile that was left before they were written (path, its placements)
    private static readonly List<(string Path, Dictionary<(string Mod, bool Window, string Id), Entry> Entries)> Left = [];
    // the file is left as it is this start, placements stay in memory: it could not be read (locked, no permission), or a
    // newer Kiln wrote it (a higher version: writing it would drop what only that one reads, for every mod)
    private static bool _readOnly;

    /// <summary>How long after a change the file is written (a drag changes it every frame). Tests set it.</summary>
    internal static TimeSpan Debounce = TimeSpan.FromSeconds(1);

    /// <summary>The file: the profile's config folder when one is active, else kiln/config; null when it cannot be worked out.</summary>
    public static string? FilePath
    {
        get
        {
            try
            {
                return Path.Combine(KilnPaths.Config, FileName);
            }
            catch
            {
                return null;
            }
        }
    }

    public static void EnsureLoaded()
    {
        lock (Lock) LoadLocked();
    }

    private static void LoadLocked()
    {
        var path = FilePath;
        if (_loaded && path == _path) return;
        if (_loaded && _dirty && !_readOnly && _path is { } was)
        {
            // the profile changed within a second of a change: that is still written, by the flush that is on its way
            Left.RemoveAll(l => l.Path == was);
            Left.Add((was, _entries));
        }
        _loaded = true;
        _path = path;
        var at = Left.FindIndex(l => l.Path == path);
        if (at >= 0)
        {
            (_entries, _readOnly, _dirty) = (Left[at].Entries, false, true);
            Left.RemoveAt(at);
            ScheduleLocked();
        }
        else
        {
            _dirty = false;
            _entries = Read(path, out _readOnly);
        }
        // the other profile's windows are placed anew
        if (Stamps.Count > 0) Stamps.Clear();
    }

    public static Entry? Get(string mod, bool window, string id) => Get(mod, window, id, out _);

    /// <summary><see cref="Get(string, bool, string)"/>, and the number of the layout change that made the entry what it is
    /// (0: none this start).</summary>
    internal static Entry? Get(string mod, bool window, string id, out int stamp)
    {
        lock (Lock)
        {
            LoadLocked();
            stamp = Stamps.Count > 0 && Stamps.TryGetValue((mod, window, id), out var s) ? s : 0;
            return _entries.TryGetValue((mod, window, id), out var e) ? e : null;
        }
    }

    /// <summary>Every remembered placement of the active profile, as it is now (Ui.Layouts saves them). An entry 33.x left under
    /// "kiln" that a mod has taken over is left out: it is the same window. Any thread.</summary>
    internal static Dictionary<(string Mod, bool Window, string Id), Entry> All()
    {
        lock (Lock)
        {
            LoadLocked();
            var all = new Dictionary<(string Mod, bool Window, string Id), Entry>(_entries);
            foreach (var (k, e) in _entries)
                if (e.AlsoKilns) all.Remove(("kiln", k.Window, k.Id));
            return all;
        }
    }

    /// <summary>Puts a layout's placements in place, all at once (null: nothing remembered, the window goes back to its
    /// options), and answers what was there before for the same keys. The windows and screens that are open follow in their
    /// next frame; until then nothing they draw is remembered (<see cref="Put"/>'s stamp). Any thread.</summary>
    internal static Dictionary<(string Mod, bool Window, string Id), Entry?> Apply(
        IReadOnlyDictionary<(string Mod, bool Window, string Id), Entry?> changes)
    {
        var before = new Dictionary<(string Mod, bool Window, string Id), Entry?>(changes.Count);
        lock (Lock)
        {
            LoadLocked();
            if (changes.Count == 0) return before;
            _stamp++;
            foreach (var (k, v) in changes)
            {
                var had = _entries.TryGetValue(k, out var was);
                before[k] = had ? was : null;
                if (v is { } e) _entries[k] = e with { AlsoKilns = had && was.AlsoKilns };
                else if (had) _entries.Remove(k);
                Stamps[k] = _stamp;
            }
            _dirty = true;
            ScheduleLocked();
        }
        return before;
    }

    // under Lock: the debounced write
    private static void ScheduleLocked()
    {
        if (_scheduled) return;
        _scheduled = true;
        var wait = Debounce;
        using (ExecutionContext.IsFlowSuppressed() ? default(AsyncFlowControl?) : ExecutionContext.SuppressFlow())
            _ = Task.Run(async () =>
            {
                if (wait > TimeSpan.Zero) await Task.Delay(wait).ConfigureAwait(false);
                Flush();
            });
    }

    /// <summary>A live mod's screen or window made with no mod on the thread (its own thread, a timer, the rest of an await)
    /// goes on from where the player left it on 33.x, which remembered it under "kiln": the mod's own entry wins, else it starts
    /// as a copy of that one. The old entry stays in the file, so 33.x still finds it. Kiln's own remembered windows and
    /// screens (ids that start with "kiln-" or "kiln.") are never taken over. Nothing is written until something changes.
    /// Any thread.</summary>
    public static void GoOnFromKilns(string mod, bool window, string id)
    {
        if (id.StartsWith("kiln-", StringComparison.Ordinal) || id.StartsWith("kiln.", StringComparison.Ordinal)) return;
        lock (Lock)
        {
            LoadLocked();
            if (!_entries.TryGetValue(("kiln", window, id), out var old)) return;
            _entries[(mod, window, id)] = (_entries.TryGetValue((mod, window, id), out var own) ? own : old) with { AlsoKilns = true };
        }
    }

    /// <summary>Remembers a placement. <paramref name="stamp"/>: the layout change the caller planned from
    /// (<see cref="Get(string, bool, string, out int)"/>); when a layout was called up since, that one wins.</summary>
    public static void Put(string mod, bool window, string id, Entry entry, int? stamp = null)
    {
        lock (Lock)
        {
            LoadLocked();
            if (stamp is { } planned && planned != (Stamps.TryGetValue((mod, window, id), out var now) ? now : 0)) return;
            if (_entries.TryGetValue((mod, window, id), out var was) && was.AlsoKilns) entry = entry with { AlsoKilns = true };
            _entries[(mod, window, id)] = entry;
            _dirty = true;
            ScheduleLocked();
        }
    }

    /// <summary>Whether the mod has anything remembered (a screen or a window): the Settings page shows a mod's "Clear UI
    /// placement" button only then (nothing to clear, no button). Any thread.</summary>
    public static bool HasEntries(string mod)
    {
        lock (Lock)
        {
            LoadLocked();
            foreach (var (k, _) in _entries)
                if (string.Equals(k.Mod, mod, StringComparison.Ordinal)) return true;
            return false;
        }
    }

    /// <summary>Forgets every placement the mod remembers — its screens and its windows: the entries go, the file is written
    /// a moment after (as a change's write; a caller that wants it at once calls <see cref="Flush"/>). The store reads live, so
    /// the next appearance of a cleared screen or window is at its options' place. RemoveMod only drops the entries: a screen or
    /// window open at this moment is drawn again and remembered from there. Settings' "Clear UI placement" pairs this with
    /// <see cref="UiEngine.ClearPlacementOfMod"/>, which sends the mod's screens and windows (open now, or at their next open)
    /// back to their options' place and holds the save until the player moves one. Any thread.</summary>
    public static void RemoveMod(string mod)
    {
        lock (Lock)
        {
            LoadLocked();
            List<(string Mod, bool Window, string Id)> gone = [];
            foreach (var k in _entries.Keys)
                if (string.Equals(k.Mod, mod, StringComparison.Ordinal)) gone.Add(k);
            if (gone.Count == 0) return;  // nothing remembered: no write
            foreach (var k in gone)
                if (_entries.Remove(k, out var e) && e.AlsoKilns) _entries.Remove(("kiln", k.Window, k.Id));
            _dirty = true;
            ScheduleLocked();
        }
    }

    /// <summary>Writes what changed now (on the calling thread); nothing when nothing changed. The debounce worker calls it,
    /// and so does a mod's unload (<see cref="UiEngine.Retire"/>: also the game's shutdown, which unloads every mod), so a
    /// drag just before a quit is kept. Not on the render thread.</summary>
    public static void Flush()
    {
        // the snapshot is taken under WriteLock: two flushes at once (the worker and an unload) write in the order they
        // copied, so an older copy never lands over a newer one
        lock (WriteLock)
        {
            string? path;
            KeyValuePair<(string Mod, bool Window, string Id), Entry>[] copy;
            (string Path, Dictionary<(string Mod, bool Window, string Id), Entry> Entries)[] left;
            lock (Lock)
            {
                _scheduled = false;
                left = [.. Left];
                Left.Clear();
            }
            foreach (var l in left)
                if (!Write(l.Path, [.. l.Entries]))
                    lock (Lock)
                        if (_path != l.Path && !Left.Exists(x => x.Path == l.Path)) Left.Add(l);
            lock (Lock)
            {
                if (!_dirty) return;
                _dirty = false;
                path = _readOnly ? null : _path;
                copy = [.. _entries];
            }
            if (path is null || Write(path, copy)) return;
            // not written (a virus scanner or sync tool holding the file, a full disk): still to be written by the next
            // flush (the next change, a mod's unload, the game's quit), unless the file was read again from elsewhere
            lock (Lock)
                if (_path == path && !_readOnly) _dirty = true;
        }
    }

    /// <summary>Forgets what was read and not written (a game start reads the file again; the test kit's Restart).</summary>
    internal static void Forget()
    {
        lock (Lock)
        {
            _entries = [];
            _path = null;
            _loaded = _dirty = _scheduled = _readOnly = false;
            Stamps.Clear();
            Left.Clear();
        }
    }

    internal static void ResetForTests()
    {
        Forget();
        Debounce = TimeSpan.FromSeconds(1);
    }

    private static Dictionary<(string, bool, string), Entry> Read(string? path, out bool readOnly)
    {
        readOnly = false;
        var entries = new Dictionary<(string, bool, string), Entry>();
        if (path is null) return entries;
        string text;
        try
        {
            if (!File.Exists(path)) return entries;
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // writing it later would put this start's few placements over every other one the file holds
            readOnly = true;
            UiEngine.Log(LogLevel.Warn, $"{path}: {e.Message} (no remembered placements this start; the file is left as it is)");
            return entries;
        }
        // JsonDocument, not JsonNode: a key given twice (a hand-edited file) is read as the last one, where JsonObject throws
        // ArgumentException out of the read (the first Ui.Screen that remembers would throw in its mod's OnLoad)
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException e)
        {
            Corrupt(path, e.Message);
            return entries;
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                Corrupt(path, "not a JSON object");
                return entries;
            }
            if (root.TryGetProperty("version", out var version) &&
                !(version.ValueKind == JsonValueKind.Number && version.TryGetDouble(out var v) && v <= FormatVersion))
            {
                readOnly = true;
                UiEngine.Log(LogLevel.Warn, $"{path}: written by a newer Kiln (version {version.GetRawText()}): its placements are used, " +
                                            "the file is left as it is this start");
            }
            if (!root.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Object) return entries;
            foreach (var m in mods.EnumerateObject())
            {
                if (m.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var (kind, window) in new[] { ("screens", false), ("windows", true) })
                {
                    if (!m.Value.TryGetProperty(kind, out var ids) || ids.ValueKind != JsonValueKind.Object) continue;
                    foreach (var id in ids.EnumerateObject())
                        if (Parse(id.Value) is { } e) entries[(m.Name, window, id.Name)] = e;
                }
            }
        }
        return entries;
    }

    internal static Entry? Parse(JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object) return null;
        static float? Num(JsonElement o, string k)
        {
            if (!o.TryGetProperty(k, out var n) || n.ValueKind != JsonValueKind.Number || !n.TryGetDouble(out var d)) return null;
            var f = (float)d;
            return float.IsFinite(f) ? f : null;
        }
        if (Num(v, "x") is not { } x || Num(v, "y") is not { } y || Num(v, "width") is not { } w || Num(v, "height") is not { } h) return null;
        if (!(w > 0 && h > 0)) return null;
        // the optional anchor (33.x): a bad one is dropped, the centre still places the window
        (float, float, float, float)? anchor = null;
        if (v.TryGetProperty("anchor", out var a) && a.ValueKind == JsonValueKind.Object &&
            Num(a, "x") is { } ax && Num(a, "y") is { } ay && Num(a, "pivotX") is { } px && Num(a, "pivotY") is { } py &&
            px is >= 0 and <= 1 && py is >= 0 and <= 1)
            anchor = (ax, ay, px, py);
        return new Entry(x, y, w, h) { Anchor = anchor, AlsoKilns = v.TryGetProperty("alsoUnderKiln", out var also) && also.ValueKind == JsonValueKind.True,
            Fitted = v.TryGetProperty("fitted", out var fitted) && fitted.ValueKind == JsonValueKind.True };
    }

    private static void Corrupt(string path, string why)
    {
        try
        {
            File.Copy(path, path + ".bad", overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the warning below still says what happened
        }
        UiEngine.Log(LogLevel.Warn, $"{path}: {why} (kept as {FileName}.bad; screens and windows start from their options)");
    }

    /// <summary>A placement as the file has it (without alsoUnderKiln).</summary>
    internal static JsonObject ToJson(in Entry e)
    {
        var o = new JsonObject
        {
            ["x"] = Math.Round((double)e.X, 6),
            ["y"] = Math.Round((double)e.Y, 6),
            ["width"] = Math.Round((double)e.Width, 1),
            ["height"] = Math.Round((double)e.Height, 1),
        };
        if (e.Fitted) o["fitted"] = true;
        if (e.Anchor is { } a)
            o["anchor"] = new JsonObject
            {
                ["x"] = Math.Round((double)a.X, 6),
                ["y"] = Math.Round((double)a.Y, 6),
                ["pivotX"] = a.PivotX,
                ["pivotY"] = a.PivotY,
            };
        return o;
    }

    private static bool Write(string path, KeyValuePair<(string Mod, bool Window, string Id), Entry>[] entries)
    {
        try
        {
            var mods = new JsonObject();
            foreach (var g in entries.GroupBy(e => e.Key.Mod).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var m = new JsonObject();
                foreach (var (kind, window) in new[] { ("screens", false), ("windows", true) })
                {
                    var ids = new JsonObject();
                    foreach (var (k, e) in g.Where(e => e.Key.Window == window).OrderBy(e => e.Key.Id, StringComparer.Ordinal))
                    {
                        var o = ToJson(e);
                        if (e.AlsoKilns) o["alsoUnderKiln"] = true;
                        ids[k.Id] = o;
                    }
                    if (ids.Count > 0) m[kind] = ids;
                }
                mods[g.Key] = m;
            }
            var root = new JsonObject
            {
                ["comment"] = "Kiln: where the player left mods' screens and windows that remember their placement (RememberPlacement). " +
                              "x, y: the centre as a fraction of the screen; width, height: pixels at UI scale 1; anchor (optional): the point " +
                              "pivotX, pivotY of the window (fractions of it) at x, y; alsoUnderKiln: an older Kiln kept it under " +
                              "\"kiln\", and that entry is still there for it; fitted: the size is Kiln's, the player only moved it. Delete an entry, or the file, to forget it.",
                ["version"] = FormatVersion,
                ["mods"] = mods,
            };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Warn, $"saving {path}: {e.Message}");
            return false;
        }
    }
}
