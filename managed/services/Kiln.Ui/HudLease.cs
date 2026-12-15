// SPDX-License-Identifier: MIT
// Kiln's own HUD editor's way to the exclusive arrangement lease (HudPanels.BeginForKiln): the edits the HUD page and the arrange
// mode make, as an interface the model's tests fake, and the page's short lease (begin, edit, apply) as one helper. The mods'
// HudArrangement is the same lease; a mod-made editor and Kiln's own exclude each other through it.
namespace Kiln;

/// <summary>The edits of an arrangement lease, by entry (the entry's snapshot is found when the edit is made).</summary>
internal interface IHudLease
{
    /// <summary>The lease is still Kiln's (not ended, not taken away by an unload).</summary>
    bool IsActive { get; }

    /// <summary>Puts the entry's top left at display pixels (<see cref="HudArrangement.MoveTo"/>); false when the entry is gone or
    /// not measured.</summary>
    bool MoveTo(HudEntry entry, float x, float y);

    /// <summary>Sets the entry's scale (<see cref="HudArrangement.Resize"/>); false for one that cannot be scaled.</summary>
    bool Resize(HudEntry entry, float scale);

    /// <summary>Hides or shows the entry in ordinary play.</summary>
    bool SetHidden(HudEntry entry, bool hidden);

    /// <summary>Stages the entry's defaults.</summary>
    bool Reset(HudEntry entry);

    /// <summary>Stages the defaults of every entry.</summary>
    bool ResetAll();

    /// <summary>Saves the draft in the active profile and ends the lease.</summary>
    bool Apply();

    /// <summary>Drops the draft and ends the lease.</summary>
    void Cancel();
}

/// <summary>How a short edit ended.</summary>
internal enum HudEditResult
{
    /// <summary>Done and saved.</summary>
    Done = 0,
    /// <summary>Another HUD editor (a mod's) holds the lease, or the HUD cannot be arranged here: nothing changed.</summary>
    Busy = 1,
    /// <summary>The lease was had, but the edit or the save did not go through (the entry went away): nothing changed.</summary>
    Failed = 2,
}

/// <summary>The page's edits: a short lease for one change, begun, made and applied in one go.</summary>
internal static class HudQuickEdit
{
    /// <summary>Begins a lease with <paramref name="begin"/>, makes <paramref name="edit"/> and applies it. Busy when no lease was
    /// to be had. A failed edit, or an exception, cancels the lease: it never stays held.</summary>
    public static HudEditResult Run(Func<IHudLease?> begin, Func<IHudLease, bool> edit)
    {
        var lease = begin();
        if (lease is null) return HudEditResult.Busy;
        try
        {
            if (edit(lease) && lease.Apply()) return HudEditResult.Done;
            lease.Cancel();
            return HudEditResult.Failed;
        }
        catch
        {
            lease.Cancel();
            throw;
        }
    }
}

/// <summary>Kiln's lease over <see cref="HudArrangement"/>: finds the entry's snapshot in the list the editor read this frame.</summary>
internal sealed class KilnLease(HudArrangement lease) : IHudLease
{
    private IReadOnlyList<HudPanelSnapshot> _panels = [];

    /// <summary>Starts Kiln's own lease; null while another editor has it, or the HUD cannot be arranged here.</summary>
    public static KilnLease? Begin() => HudPanels.BeginForKiln() is { } l ? new KilnLease(l) : null;

    /// <summary>The snapshots the editor's entries came from (this frame's <see cref="Hud.Panels"/>).</summary>
    public void Use(IReadOnlyList<HudPanelSnapshot> panels) => _panels = panels;

    public bool IsActive => lease.IsActive;

    private HudPanelSnapshot? Find(HudEntry e)
    {
        foreach (var p in _panels)
            if (p.ModId == e.ModId && p.Id == e.Id) return p;
        return null;
    }

    public bool MoveTo(HudEntry entry, float x, float y) => Find(entry) is { } p && lease.MoveTo(p, x, y);

    public bool Resize(HudEntry entry, float scale) => Find(entry) is { } p && lease.Resize(p, scale);

    public bool SetHidden(HudEntry entry, bool hidden) => Find(entry) is { } p && lease.SetHidden(p, hidden);

    public bool Reset(HudEntry entry) => Find(entry) is { } p && lease.Reset(p);

    public bool ResetAll() => lease.ResetAll();

    public bool Apply() => lease.Apply();

    public void Cancel() => lease.Cancel();
}
