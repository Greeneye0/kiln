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

    /// <summary>The offset (UI units) that puts a bar's top left at <paramref name="target"/> display pixels when its home is
    /// <paramref name="home"/>, as a step from <paramref name="current"/>: the move rounds to whole units and a half unit counts as
    /// one, so a one pixel nudge on a display with two pixels a unit still moves the bar.</summary>
    public static float OffsetFor(float target, float home, float unitPixels, float current)
    {
        var want = (target - home) / unitPixels;
        return current + MathF.Round(want - current, MidpointRounding.AwayFromZero);
    }
}

/// <summary>The arrange mode's lease with the bars in it.</summary>
internal sealed class HudBarsArrange(IHudLease inner, IBarsBackend backend) : IHudLease
{
    // What is known of one bar: where it stands without its offset (its home), in display pixels, and when the game last had to
    // catch up with an offset change.
    private struct Home
    {
        public bool Known;
        public float X, Y, UnitPixels;
        public float SeenDx, SeenDy;  // the offset (units) the home was last measured with, or the draft's last value
        public ulong ChangedAt;       // the UI frame that was the latest when the offset last changed
    }

    // The game shows an offset change at the next UI tick and draws the bar after it: a rectangle from a frame this many frames
    // later or more shows it
    internal const ulong CatchUpFrames = 2;

    private readonly BarsLayout _saved = backend.ReadSaved();
    private BarsLayout _draft = backend.ReadSaved();
    private readonly Home[] _homes = new Home[3];
    private bool _previewing;

    /// <summary>The panels' lease.</summary>
    public IHudLease Inner => inner;

    /// <summary>The bars the draft has (the saved layout until something is moved).</summary>
    public BarsLayout Layout => _draft;

    /// <summary>The draft differs from the saved layout.</summary>
    public bool Dirty => _draft != _saved;

    public bool IsActive => inner.IsActive;

    // ---- the entries ----

    /// <summary>The entries of the bars the game drew in the latest frame, when the bar edits work. A bar's rectangle is where its
    /// home and the draft's offset put it, so it follows the pointer at once; the home is measured from the game's rectangle only
    /// when the game has had time to show the last change (a move in flight would otherwise be counted twice).</summary>
    /// <param name="anchors">The bars as the game drew them (indexed by bar), or null when unavailable.</param>
    /// <param name="frame">The latest UI frame of the anchors.</param>
    /// <param name="displayHeight">The height of the display in pixels.</param>
    public IReadOnlyList<HudEntry> Entries(IReadOnlyList<PlayerBarAnchor>? anchors, ulong frame, float displayHeight)
    {
        var list = new List<HudEntry>(3);
        if (anchors is null || !backend.Support().Bars) return list;
        foreach (var bar in BarColors.Bars)
        {
            if ((int)bar >= anchors.Count) continue;
            var a = anchors[(int)bar];
            var size = a.ScreenSize;
            if (!a.IsVisible || !a.HasScreenRect || !(size.X > 0 && size.Y > 0) || !float.IsFinite(a.ScreenPosition.X) || !float.IsFinite(a.ScreenPosition.Y)
                || !float.IsFinite(size.X) || !float.IsFinite(size.Y))
                continue;
            var edit = _draft.Of(bar);
            var ppu = HudBarItems.UnitPixels(a, displayHeight);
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
                if (a.Frame >= h.ChangedAt + CatchUpFrames) Measure(ref h, a, edit, ppu);
                h.UnitPixels = ppu;
            }
            list.Add(HudBarItems.Entry(bar, edit, new UiRect(h.X + edit.X * h.UnitPixels, h.Y + edit.Y * h.UnitPixels, size.X, size.Y)));
        }
        return list;
    }

    private static void Measure(ref Home h, PlayerBarAnchor a, BarEdit edit, float ppu)
    {
        h.UnitPixels = ppu;
        h.X = a.ScreenPosition.X - edit.X * ppu;
        h.Y = a.ScreenPosition.Y - edit.Y * ppu;
    }

    // ---- the edits ----

    public bool MoveTo(HudEntry entry, float x, float y)
    {
        if (!IsBarEntry(entry, out var bar)) return inner.MoveTo(entry, x, y);
        ref var h = ref _homes[(int)bar];
        if (!inner.IsActive || !h.Known || !float.IsFinite(x) || !float.IsFinite(y)) return false;
        var e = _draft.Of(bar);
        Change(BarsOps.Move(_draft, bar, HudBarItems.OffsetFor(x, h.X, h.UnitPixels, e.X), HudBarItems.OffsetFor(y, h.Y, h.UnitPixels, e.Y)));
        return true;
    }

    // a bar cannot be scaled, and hiding stays on the page
    public bool Resize(HudEntry entry, float scale) => !HudBarItems.IsBar(entry) && inner.Resize(entry, scale);

    public bool SetHidden(HudEntry entry, bool hidden) => !HudBarItems.IsBar(entry) && inner.SetHidden(entry, hidden);

    public bool Reset(HudEntry entry)
    {
        if (!IsBarEntry(entry, out var bar)) return !HudBarItems.IsBar(entry) && inner.Reset(entry);
        if (!inner.IsActive) return false;
        Change(BarsOps.Move(_draft, bar, 0, 0));  // the offset only: hide, colours and order are the page's
        return true;
    }

    public bool ResetAll()
    {
        var ok = inner.ResetAll();
        var next = _draft;
        foreach (var bar in BarColors.Bars) next = BarsOps.Move(next, bar, 0, 0);
        Change(next);
        return ok;
    }

    /// <summary>Saves the panels, then the bars draft in the profile with them. The saved bars are Kiln's own set again.</summary>
    public bool Apply()
    {
        var ok = inner.Apply();
        if (ok && Dirty) backend.WriteSaved(_draft);
        Release();
        return ok;
    }

    /// <summary>Drops both drafts: the panels' lease ends and the saved bars are shown again.</summary>
    public void Cancel()
    {
        inner.Cancel();
        Release();
    }

    /// <summary>Shows the saved bars again (the arrange mode ended, whatever way). Does nothing when the draft was never shown.</summary>
    public void Release()
    {
        if (!_previewing) return;
        _previewing = false;
        backend.Preview(null);
    }

    private bool IsBarEntry(HudEntry e, out HudBar bar)
    {
        bar = HudBarItems.BarOf(e) ?? default;
        return HudBarItems.BarOf(e) is not null;
    }

    private void Change(BarsLayout next)
    {
        if (next == _draft) return;
        _draft = next;
        if (next == _saved) Release();
        else
        {
            _previewing = true;
            backend.Preview(next);
        }
    }
}
