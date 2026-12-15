// SPDX-License-Identifier: MIT
// The HUD page's editor of the player's bars, without drawing: the draft (the saved layout and the player's unsaved changes to it),
// the exclusive arrangement lease it holds while the draft differs from the saved layout, the live preview (the draft is Kiln's own
// set of bar edits while it exists), Apply (saved in the profile's "bars" section) and Discard (the saved layout is Kiln's set
// again). The edits themselves are the pure functions of BarsOps (HudBars.cs); the page (PageHud.Bars.cs) only draws and calls.
// docs/kiln/ui.md, "The player's own bars in the HUD editor". Render thread.
namespace Kiln;

/// <summary>Where the editor reads and writes (the tests and the UI preview give their own).</summary>
internal interface IBarsBackend
{
    /// <summary>The saved layout of the active profile.</summary>
    BarsLayout ReadSaved();

    /// <summary>Saves the layout in the active profile.</summary>
    void WriteSaved(BarsLayout layout);

    /// <summary>Shows <paramref name="layout"/> as Kiln's own bar edits; null: the saved layout again.</summary>
    void Preview(BarsLayout? layout);

    /// <summary>What the page may offer.</summary>
    BarEditsSupport Support();
}

/// <summary>The real backend: the profile's "bars" section and <see cref="PlayerBarEdits"/>.</summary>
internal sealed class LiveBarsBackend : IBarsBackend
{
    public static readonly LiveBarsBackend Instance = new();

    public BarsLayout ReadSaved() => HudLayouts.ReadBars();

    public void WriteSaved(BarsLayout layout) => HudLayouts.WriteBars(layout);

    public void Preview(BarsLayout? layout) => PlayerBarEdits.Preview(layout);

    public BarEditsSupport Support() => PlayerBarEdits.Support();
}

/// <summary>The draft of the bars.</summary>
internal sealed class HudBarsEditor(IBarsBackend backend, Func<IHudLease?> beginLease)
{
    private BarsLayout? _draft;
    private IHudLease? _lease;

    /// <summary>The layout the profile has.</summary>
    public BarsLayout Saved => backend.ReadSaved();

    /// <summary>The layout the page shows: the draft, else the saved one.</summary>
    public BarsLayout Layout => _draft ?? Saved;

    /// <summary>The draft differs from the saved layout: an Apply would write something, and leaving asks first.</summary>
    public bool Dirty => _draft is not null && _draft != Saved;

    /// <summary>The editor holds an active arrangement lease (it has a draft that differs).</summary>
    public bool HoldsLease => _lease is { IsActive: true };

    /// <summary>What the page may offer (the table's call, the capability rows, what the hooks say).</summary>
    public BarEditsSupport Support => backend.Support();

    /// <summary>Drops a stale draft or preview when the lease was taken away or the saved layout now matches the draft.</summary>
    public void Sync()
    {
        if (_draft is null && _lease is null) return;
        if (_lease is not { IsActive: true } || _draft == Saved) Release(apply: false);
    }

    /// <summary>Makes the edit <paramref name="change"/> of the layout, as a draft: takes the lease on the first change, shows the
    /// result as Kiln's own bars at once. <see cref="HudEditResult.Busy"/> when another HUD editor holds the lease (nothing changes);
    /// a change that leaves the layout as saved ends the draft (the lease goes).</summary>
    public HudEditResult Edit(Func<BarsLayout, BarsLayout> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        Sync();
        var next = change(Layout);
        if (next == Layout) return HudEditResult.Done;
        if (_lease is null)
        {
            _lease = beginLease();
            if (_lease is null) return HudEditResult.Busy;
        }
        _draft = next;
        if (next == Saved)
        {
            Release(apply: false);  // back to what is saved: nothing is held for it
            return HudEditResult.Done;
        }
        backend.Preview(next);
        return HudEditResult.Done;
    }

    /// <summary>Saves the draft in the profile and ends the lease. False when there was no change, or the lease was lost.</summary>
    public bool Apply()
    {
        if (!Dirty) return false;
        var draft = _draft!;
        if (_lease is not { IsActive: true })
        {
            Discard();
            return false;
        }
        backend.WriteSaved(draft);
        Release(apply: true);
        return true;
    }

    /// <summary>Drops the draft, shows the saved layout again, and ends the lease.</summary>
    public void Discard()
    {
        if (_draft is null && _lease is null) return;
        Release(apply: false);
    }

    private void Release(bool apply)
    {
        var lease = _lease;
        _lease = null;
        _draft = null;
        backend.Preview(null);  // the saved layout is Kiln's again (just written, when applied)
        if (lease is { IsActive: true })
        {
            if (apply) lease.Apply();  // the lease ends; the panels have no change of their own
            else lease.Cancel();
        }
    }
}
