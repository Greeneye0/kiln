// SPDX-License-Identifier: MIT
// What the arrange mode does with its input, without drawing or devices (HudArrange.cs reads the mouse, keys and controller and
// calls these; tests drive them with a fake lease): the selection, picking with the pointer, a drag that keeps the pointer's
// grab offset and snaps, nudges, scale steps, hide and reset, the draft's dirty state and what Esc asks. Every change goes to the
// exclusive lease (IHudLease: MoveTo, Resize, SetHidden, Reset), which keeps it a draft until Apply.
namespace Kiln;

/// <summary>The arrange mode's brain: one per opening.</summary>
internal sealed class HudArrangeController(IHudLease lease)
{
    /// <summary>Pointer movement (pixels) before a press begins moving and snapping the entry: a plain click selects it without
    /// snapping or dirtying the draft.</summary>
    internal const float DragThreshold = 2f;

    private IReadOnlyList<HudEntry> _entries = [];
    private IReadOnlyList<HudEntry> _ordered = [];
    private HudGeometry.Grab _grab;
    private float _dragStartX, _dragStartY;
    private bool _dragMoved;
    private string? _dragKey;
    private bool _begun;

    /// <summary>The entries of this frame, in the editor's order (<see cref="HudList.Flat"/>).</summary>
    public IReadOnlyList<HudEntry> Entries => _ordered;

    /// <summary>The display, as the rectangle entries must stay in.</summary>
    public UiRect Screen { get; private set; }

    /// <summary>The selected entry's key, or null.</summary>
    public string? Selected { get; private set; }

    /// <summary>The selected entry as this frame shows it, or null (nothing selected, or it went).</summary>
    public HudEntry? SelectedEntry => Selected is null ? null : _entries.FirstOrDefault(e => e.Key == Selected);

    /// <summary>Snap to the display's edges and centre lines and to other entries' edges (on by default; Alt bypasses it).</summary>
    public bool Snap { get; set; } = true;

    /// <summary>What the arrangement began with and what differs now.</summary>
    public HudDraft Draft { get; } = new();

    /// <summary>The lease's edits go on (it was not ended or taken away).</summary>
    public bool Active => lease.IsActive;

    /// <summary>An entry is being dragged.</summary>
    public bool Dragging => _dragKey is not null;

    /// <summary>The lines the last drag step snapped to, for the guides; null axes when none.</summary>
    public HudGeometry.Snapped? Guides { get; private set; }

    /// <summary>Anything differs from how the arrangement began.</summary>
    public bool Dirty => Draft.Dirty(_entries) || (lease is HudBarsArrange { Dirty: true });

    /// <summary>How many entries differ.</summary>
    public int ChangedCount => Draft.Changed(_entries) + (lease is HudBarsArrange bars ? bars.ExtraChangedCount(Draft, _entries) : 0);

    /// <summary>The selected entry is laid out inside another (buffs, shroud, oxygen): moving the outer part carries it. For a hint.</summary>
    public bool SelectedIsInner => SelectedEntry is { } e && HudList.IsInner(e);

    /// <summary>Takes this frame's entries and the display. The first frame with entries is the draft's starting point; entries
    /// that come later (a game part the game opens) count from their first layout. A selection that went is dropped.</summary>
    public void Refresh(IEnumerable<HudEntry> entries, UiRect screen)
    {
        _entries = entries as IReadOnlyList<HudEntry> ?? entries.ToList();
        _ordered = HudList.Flat(HudList.Groups(_entries));
        Screen = screen;
        if (!_begun && _entries.Count > 0)
        {
            _begun = true;
            Draft.Begin(_entries);
        }
        else Draft.Note(_entries);
        if (Selected is not null && _entries.All(e => e.Key != Selected)) Selected = null;
        if (_dragKey is not null && _entries.All(e => e.Key != _dragKey))
        {
            _dragKey = null;
            _dragMoved = false;
            Guides = null;
        }
    }

    /// <summary>Selects an entry (a click in the list); one without a rectangle cannot be selected. Null clears it.</summary>
    public bool Select(string? key)
    {
        if (key is null)
        {
            Selected = null;
            return true;
        }
        if (_entries.FirstOrDefault(e => e.Key == key) is not { HasRect: true }) return false;
        Selected = key;
        return true;
    }

    /// <summary>Tab, Shift+Tab, the D-pad and the shoulder buttons: the next (or previous) entry that has a rectangle.</summary>
    public void Cycle(int delta) => Selected = HudList.Step(_ordered, Selected, delta) ?? Selected;

    /// <summary>The pointer went down at (<paramref name="x"/>, <paramref name="y"/>) over the screen's play view (not over the
    /// panel): picks the smallest entry there and starts dragging it with the grab offset. Over nothing it clears the selection.
    /// True when an entry was taken.</summary>
    public bool PointerDown(float x, float y)
    {
        if (HudGeometry.Pick(_entries, x, y) is not { } e)
        {
            Selected = null;
            _dragKey = null;
            _dragMoved = false;
            Guides = null;
            return false;
        }
        Selected = e.Key;
        _grab = HudGeometry.GrabAt(e.Rect, x, y);
        _dragStartX = x;
        _dragStartY = y;
        _dragMoved = false;
        Guides = null;
        _dragKey = e.Key;
        return true;
    }

    /// <summary>The pointer moved (or stays) while the button is held: once it has moved past <see cref="DragThreshold"/> from
    /// where it went down, moves the dragged entry with the same grab offset, snapped unless <see cref="Snap"/> is off or
    /// <paramref name="bypassSnap"/> (Alt) is held.</summary>
    public void PointerMove(float x, float y, bool bypassSnap)
    {
        if (_dragKey is null || _entries.FirstOrDefault(e => e.Key == _dragKey) is not { HasRect: true } e) return;
        if (!_dragMoved)
        {
            float dx = x - _dragStartX, dy = y - _dragStartY;
            if (dx * dx + dy * dy < DragThreshold * DragThreshold) return;
            _dragMoved = true;
        }
        var (tx, ty) = HudGeometry.DragTo(_grab, x, y, e.Rect.Width, e.Rect.Height, Screen);
        var family = HudList.Family(e, _entries);
        var others = _entries.Where(o => o.HasRect && !family.Contains(o.Key)).Select(o => o.Rect);
        var snapped = HudGeometry.Snap(tx, ty, e.Rect.Width, e.Rect.Height, Screen, others, HudGeometry.SnapThreshold(Screen.Height), Snap, bypassSnap);
        Guides = snapped;
        lease.MoveTo(e, snapped.X, snapped.Y);
    }

    /// <summary>The button was let go: the drag ends.</summary>
    public void PointerUp()
    {
        _dragKey = null;
        _dragMoved = false;
        Guides = null;
    }

    /// <summary>An arrow key: one pixel, ten with Shift; the selection moves and snapping stays out of it.</summary>
    public bool Nudge(int stepsX, int stepsY, bool shift)
    {
        if (SelectedEntry is not { HasRect: true } e || (stepsX == 0 && stepsY == 0)) return false;
        if (lease is HudBarsArrange bars && HudBarItems.IsBar(e)) return bars.Nudge(e, stepsX, stepsY, shift);
        var (x, y) = HudGeometry.Nudge(e.Rect, stepsX, stepsY, shift, Screen);
        return lease.MoveTo(e, x, y);
    }

    /// <summary>The wheel, a key or a trigger over a selection that can be scaled: <paramref name="steps"/> notches (up positive)
    /// of 0.05, within the entry's limits. False for one that cannot be scaled or is at its limit.</summary>
    public bool ScaleSteps(int steps)
    {
        if (SelectedEntry is not { } e || HudGeometry.ScaleBy(e, steps) is not { } scale) return false;
        return lease.Resize(e, scale);
    }

    /// <summary>The selection's exact scale (the panel's stepper), within its limits.</summary>
    public bool SetScale(float scale)
    {
        if (SelectedEntry is not { Resizable: true } e || !float.IsFinite(scale)) return false;
        return lease.Resize(e, Math.Clamp(scale, e.MinScale, e.MaxScale));
    }

    /// <summary>The selection's top left typed or stepped in the panel, kept inside the display.</summary>
    public bool MoveSelectionTo(float x, float y)
    {
        if (SelectedEntry is not { HasRect: true } e || !float.IsFinite(x) || !float.IsFinite(y)) return false;
        var (cx, cy) = HudGeometry.Inside(x, y, e.Rect.Width, e.Rect.Height, Screen);
        return lease.MoveTo(e, cx, cy);
    }

    /// <summary>H, X, the panel's switch: hides the selection in play, or shows it again. A hidden entry is still drawn (dashed)
    /// here and still selectable.</summary>
    public bool ToggleHidden() => SelectedEntry is { Editable: true } e && lease.SetHidden(e, !e.Layout.Hidden);

    /// <summary>R, Y, the panel's button: the selection's defaults go into the draft.</summary>
    public bool ResetSelected() => SelectedEntry is { Editable: true } e && lease.Reset(e);

    /// <summary>Every entry's defaults go into the draft.</summary>
    public bool ResetAll() => lease.ResetAll();

    /// <summary>Esc, B, Cancel: close at once when nothing differs, else ask whether to discard.</summary>
    public HudExit Back() => Dirty ? HudExit.Ask : HudExit.Close;

    /// <summary>Enter, A, Apply: saves the draft and ends the lease.</summary>
    public bool Apply() => lease.Apply();

    /// <summary>Discards the draft and ends the lease.</summary>
    public void Cancel() => lease.Cancel();
}
