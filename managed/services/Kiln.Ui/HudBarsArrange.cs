// SPDX-License-Identifier: MIT
// The player's own bars in the arrange mode (HudArrange.cs): the health, mana and stamina bars as three more entries the player
// drags like panels. The arrange mode only knows entries and a lease, so the bars come as entries (HudBarItems: a group of their
// own, the rectangle the game drew, the layout's offset as the entry's offset) and the lease is wrapped (HudBarsArrange): an edit
// of a bar entry changes the bars draft and shows it at once as Kiln's own bar edits (PlayerBarEdits.Preview), every other edit
// goes to the panels' lease. Apply saves the bars with the panels (the "bars" section of the layout file), Cancel shows the saved
// bars again. Only a bar's place is edited here; hide, colours and order stay on the HUD page. Pure given the anchors and the
// backend: tests give both. docs/kiln/ui.md, "The player's own bars in the HUD editor". Render thread.
namespace Kiln;

/// <summary>The bars as entries of the arrange mode.</summary>
internal static class HudBarItems
{
    /// <summary>The owner id of a bar's entry (a game part's is "@kiln").</summary>
    public const string ModId = "@kiln.bars";

    /// <summary>The entry id of a bar.</summary>
    public static string Id(HudBar bar) => "bar-" + bar.ToString().ToLowerInvariant();

    /// <summary>The entry is one of the bars.</summary>
    public static bool IsBar(HudEntry e) => e.ModId == ModId;

    /// <summary>The bar of an entry; null for any other entry.</summary>
    public static HudBar? BarOf(HudEntry e)
    {
        if (!IsBar(e)) return null;
        foreach (var bar in BarColors.Bars)
            if (e.Id == Id(bar)) return bar;
        return null;
    }

    /// <summary>Display pixels in one UI unit of the bars' offsets (the game's canvas unit): the bar's own screen size over its
    /// canvas size, else the display's height over the 1080 canvas.</summary>
    public static float UnitPixels(PlayerBarAnchor a, float displayHeight)
    {
        var ppu = a.CanvasSize.Y > 0 && a.ScreenSize.Y > 0 ? a.ScreenSize.Y / a.CanvasSize.Y : displayHeight / 1080f;
        return float.IsFinite(ppu) && ppu > 0 ? ppu : 1f;
    }

    /// <summary>The entry of a bar at <paramref name="rect"/> (display pixels) with the layout's offset for it. The bar cannot be
    /// scaled; its defaults are the game's own place.</summary>
    public static HudEntry Entry(HudBar bar, BarEdit edit, UiRect rect)
    {
        var name = PageHud.BarName(bar);
        return new HudEntry(ModId, Id(bar), name, "Kiln", HudGroupKind.Bars, rect, false, 1f, 1f,
            new HudPanelLayout(HudAnchor.TopLeft, edit.X, edit.Y), new HudPanelLayout(HudAnchor.TopLeft, 0, 0));
    }

    /// <summary>The whole-unit offset that puts a bar's top left nearest to <paramref name="target"/> display pixels when its home
    /// is <paramref name="home"/>: depends only on the target (never the current offset), so holding a drag at a half-unit pixel
    /// never oscillates.</summary>
    public static float OffsetFor(float target, float home, float unitPixels) =>
        MathF.Round((target - home) / unitPixels, MidpointRounding.AwayFromZero);

    /// <summary>Keeps a whole-unit <paramref name="offset"/> inside [<paramref name="screenMin"/>, <paramref name="screenMax"/>]
    /// for a bar <paramref name="size"/> display pixels wide/tall, so rounding to whole UI units never steps outside the screen
    /// bounds at any UI scale. A bar larger than the display sits at the near edge.</summary>
    public static float ClampOffset(float offset, float home, float size, float unitPixels, float screenMin, float screenMax)
    {
        if (!(unitPixels > 0) || !float.IsFinite(unitPixels) || !(screenMax > screenMin)) return offset;
        var minU = MathF.Ceiling((screenMin - home) / unitPixels - 1e-5f);
        var maxU = MathF.Floor((screenMax - size - home) / unitPixels + 1e-5f);
        return minU > maxU ? minU : Math.Clamp(offset, minU, maxU);
    }
}

/// <summary>The arrange mode's lease with the bars in it.</summary>
internal sealed class HudBarsArrange : IHudLease
{
    // What is known of one bar: where it stands without its offset (its home), its screen size in pixels, and when the game last
    // had to catch up with an offset change.
    private struct Home
    {
        public bool Known;
        public float X, Y, SizeX, SizeY, UnitPixels;
        public float SeenDx, SeenDy;  // the offset (units) the home was last measured with, or the draft's last value
        public ulong ChangedAt;       // the UI frame that was the latest when the offset last changed
    }

    // The game shows an offset change at the next UI tick and draws the bar after it: a rectangle from a frame this many frames
    // later or more shows it
    internal const ulong CatchUpFrames = 2;

    private readonly IHudLease _inner;
    private readonly IBarsBackend _backend;
    private readonly BarsLayout _saved;
    private BarsLayout _draft;
    private UiRect _screen;
    private readonly Home[] _homes = new Home[3];
    private bool _previewing;

    public HudBarsArrange(IHudLease inner, IBarsBackend backend)
    {
        _inner = inner;
        _backend = backend;
        _saved = backend.ReadSaved();
        _draft = _saved;
    }

    /// <summary>The panels' lease.</summary>
    public IHudLease Inner => _inner;

    /// <summary>The bars the draft has (the saved layout until something is moved).</summary>
    public BarsLayout Layout => _draft;

    /// <summary>The draft differs from the saved layout.</summary>
    public bool Dirty => _draft != _saved;

    public bool IsActive => _inner.IsActive;

    /// <summary>Display pixels per UI unit of a bar entry as last measured (1 when unknown).</summary>
    public float UnitPixelsOf(HudEntry entry) =>
        IsBarEntry(entry, out var bar) && _homes[(int)bar].Known ? _homes[(int)bar].UnitPixels : 1f;

    /// <summary>Changed bars whose difference from saved is not currently counted in <paramref name="entries"/> (e.g. a hidden or
    /// undrawn bar cleared by ResetAll, or a moved bar the game stopped drawing).</summary>
    public int ExtraChangedCount(HudDraft draft, IReadOnlyList<HudEntry> entries)
    {
        var extra = 0;
        foreach (var bar in BarColors.Bars)
        {
            if (_draft.Of(bar) == _saved.Of(bar)) continue;
            var key = HudBarItems.ModId + "/" + HudBarItems.Id(bar);
            var counted = false;
            foreach (var e in entries)
                if (e.Key == key && draft.IsChanged(e)) { counted = true; break; }
            if (!counted) extra++;
        }
        return extra;
    }

    // ---- the entries ----

    /// <summary>The entries of the bars the game drew in the latest frame, when the bar edits work. A bar hidden in the layout is
    /// skipped. A bar's rectangle is where its home and the draft's offset put it, so it follows the pointer at once; the home is
    /// measured from the game's rectangle only when the game has had time to show the last change (a move in flight would otherwise
    /// be counted twice).</summary>
    public IReadOnlyList<HudEntry> Entries(IReadOnlyList<PlayerBarAnchor>? anchors, ulong frame, float displayHeight) =>
        Entries(anchors, frame, new UiRect(0, 0, 0, displayHeight));

    /// <inheritdoc cref="Entries(IReadOnlyList{PlayerBarAnchor}?, ulong, float)"/>
    public IReadOnlyList<HudEntry> Entries(IReadOnlyList<PlayerBarAnchor>? anchors, ulong frame, UiRect screen)
    {
        _screen = screen;
        var list = new List<HudEntry>(3);
        if (anchors is null || !_backend.Support().Bars) return list;
        foreach (var bar in BarColors.Bars)
        {
            if ((int)bar >= anchors.Count) continue;
            var a = anchors[(int)bar];
            var size = a.ScreenSize;
            if (!a.IsVisible || !a.HasScreenRect || !(size.X > 0 && size.Y > 0) || !float.IsFinite(a.ScreenPosition.X) || !float.IsFinite(a.ScreenPosition.Y)
                || !float.IsFinite(size.X) || !float.IsFinite(size.Y))
                continue;
            var edit = _draft.Of(bar);
            if (edit.Hidden == true) continue;  // a bar hidden on the HUD page is skipped in arrange mode
            var ppu = HudBarItems.UnitPixels(a, screen.Height);
            ref var h = ref _homes[(int)bar];
            if (!h.Known)
            {
                h = new Home { Known = true, SeenDx = edit.X, SeenDy = edit.Y };
                Measure(ref h, a, edit, ppu);
            }
            else
            {
                if (edit.X != h.SeenDx || edit.Y != h.SeenDy)
                {
                    h.SeenDx = edit.X;
                    h.SeenDy = edit.Y;
                    h.ChangedAt = frame;
                }
                if (a.Frame >= h.ChangedAt && a.Frame - h.ChangedAt >= CatchUpFrames) Measure(ref h, a, edit, ppu);
                h.SizeX = size.X;
                h.SizeY = size.Y;
                h.UnitPixels = ppu;
            }
            list.Add(HudBarItems.Entry(bar, edit, new UiRect(h.X + edit.X * h.UnitPixels, h.Y + edit.Y * h.UnitPixels, size.X, size.Y)));
        }
        return list;
    }

    private static void Measure(ref Home h, PlayerBarAnchor a, BarEdit edit, float ppu)
    {
        h.UnitPixels = ppu;
        h.SizeX = a.ScreenSize.X;
        h.SizeY = a.ScreenSize.Y;
        h.X = a.ScreenPosition.X - edit.X * ppu;
        h.Y = a.ScreenPosition.Y - edit.Y * ppu;
    }

    // ---- the edits ----

    public bool MoveTo(HudEntry entry, float x, float y)
    {
        if (!IsBarEntry(entry, out var bar)) return _inner.MoveTo(entry, x, y);
        ref var h = ref _homes[(int)bar];
        if (!_inner.IsActive || !h.Known || !float.IsFinite(x) || !float.IsFinite(y)) return false;
        var dx = HudBarItems.OffsetFor(x, h.X, h.UnitPixels);
        var dy = HudBarItems.OffsetFor(y, h.Y, h.UnitPixels);
        ApplyOffset(bar, in h, dx, dy);
        return true;
    }

    /// <summary>Moves a bar by one arrow step (at least 1 UI unit at every UI scale, ~10 display pixels with Shift), kept strictly
    /// inside the display bounds.</summary>
    public bool Nudge(HudEntry entry, int stepsX, int stepsY, bool shift)
    {
        if (!IsBarEntry(entry, out var bar) || (stepsX == 0 && stepsY == 0)) return false;
        ref var h = ref _homes[(int)bar];
        if (!_inner.IsActive || !h.Known) return false;
        var e = _draft.Of(bar);
        var d = shift ? 10f : 1f;
        var step = MathF.Max(1f, MathF.Round(d / h.UnitPixels, MidpointRounding.AwayFromZero));
        var dx = e.X + Math.Sign(stepsX) * step;
        var dy = e.Y + Math.Sign(stepsY) * step;
        ApplyOffset(bar, in h, dx, dy);
        return true;
    }

    private void ApplyOffset(HudBar bar, in Home h, float dx, float dy)
    {
        if (_screen.Width > 0 && _screen.Height > 0)
        {
            dx = HudBarItems.ClampOffset(dx, h.X, h.SizeX, h.UnitPixels, _screen.X, _screen.X + _screen.Width);
            dy = HudBarItems.ClampOffset(dy, h.Y, h.SizeY, h.UnitPixels, _screen.Y, _screen.Y + _screen.Height);
        }
        Change(BarsOps.Move(_draft, bar, dx, dy));
    }

    // a bar cannot be scaled, and hiding stays on the page
    public bool Resize(HudEntry entry, float scale) => !HudBarItems.IsBar(entry) && _inner.Resize(entry, scale);

    public bool SetHidden(HudEntry entry, bool hidden) => !HudBarItems.IsBar(entry) && _inner.SetHidden(entry, hidden);

    public bool Reset(HudEntry entry)
    {
        if (!IsBarEntry(entry, out var bar)) return !HudBarItems.IsBar(entry) && _inner.Reset(entry);
        if (!_inner.IsActive) return false;
        Change(BarsOps.Move(_draft, bar, 0, 0));  // the offset only: hide, colours and order are the page's
        return true;
    }

    public bool ResetAll()
    {
        if (!_inner.IsActive || !_inner.ResetAll()) return false;
        var next = _draft;
        foreach (var bar in BarColors.Bars) next = BarsOps.Move(next, bar, 0, 0);
        Change(next);
        return true;
    }

    /// <summary>Saves the panels, then the bars draft in the profile with them. The saved bars are Kiln's own set again.</summary>
    public bool Apply()
    {
        var ok = _inner.Apply();
        if (ok && Dirty) _backend.WriteSaved(_draft);
        Release();
        return ok;
    }

    /// <summary>Drops both drafts: the panels' lease ends and the saved bars are shown again.</summary>
    public void Cancel()
    {
        _inner.Cancel();
        Release();
    }

    /// <summary>Shows the saved bars again (the arrange mode ended, whatever way). Does nothing when the draft was never shown.</summary>
    public void Release()
    {
        if (!_previewing) return;
        _previewing = false;
        _backend.Preview(null);
    }

    private bool IsBarEntry(HudEntry e, out HudBar bar)
    {
        if (HudBarItems.BarOf(e) is { } found)
        {
            bar = found;
            return true;
        }
        bar = default;
        return false;
    }

    private void Change(BarsLayout next)
    {
        if (next == _draft) return;
        _draft = next;
        if (next == _saved) Release();
        else
        {
            _previewing = true;
            _backend.Preview(next);
        }
    }
}
