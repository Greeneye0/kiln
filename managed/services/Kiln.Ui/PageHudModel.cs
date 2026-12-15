// SPDX-License-Identifier: MIT
// The HUD page's model (PageHud.cs), without drawing: whether the HUD can be arranged here and, when not, why in plain words
// (as codes the page words), whether "Arrange on screen" works from where the player is, what each entry's actions do, and the
// numbers the page's list and its head show. The editor's own pieces (entries, groups, badges) are HudEditorModel.cs.
#pragma warning disable KILNX033 // the redesign's own use of its experimental surface (tones)

namespace Kiln;

/// <summary>Why the HUD page, or one of its actions, does not work now.</summary>
internal enum HudReason
{
    /// <summary>Nothing is wrong.</summary>
    None = 0,
    /// <summary>Kiln's overlay does not draw here, so no HUD can be arranged (<see cref="HudInputs.OverlayWhy"/> says why when it can).</summary>
    OverlayOff = 1,
    /// <summary>A dedicated server has no HUD.</summary>
    Server = 2,
    /// <summary>Not in a world: there is no HUD.</summary>
    NoWorld = 3,
    /// <summary>The game's parts cannot be read, moved or hidden on this game build (<see cref="HudInputs.PartsWhy"/>).</summary>
    PartsUnavailable = 4,
    /// <summary>The game's parts cannot be scaled on this game build (moving and hiding work).</summary>
    ScaleUnavailable = 5,
    /// <summary>The pause menu is open: the game draws no HUD behind it, and Kiln cannot close it for the player.</summary>
    PausedMenu = 6,
    /// <summary>Another game screen is open (the inventory, the map): arranging starts from the play view.</summary>
    OtherScreen = 7,
    /// <summary>A mod's HUD editor holds the arrangement: another HUD editor is open.</summary>
    EditorBusy = 8,
    /// <summary>The page's own bar editor holds the arrangement with unsaved changes: apply or discard them first.</summary>
    BarsPending = 9,
}

/// <summary>One line the page says about what is available.</summary>
/// <param name="Reason">Which.</param>
/// <param name="Tone">How it reads: a warning when the player's way is blocked, information for what is only less.</param>
/// <param name="Detail">The words of the part that knows more (the game parts' own reason); empty otherwise.</param>
internal readonly record struct HudNote(HudReason Reason, UiTone Tone, string Detail = "");

/// <summary>What the page reads of the world, once a frame.</summary>
/// <param name="HudAvailable">Kiln can arrange panels here (<see cref="Hud.Available"/>).</param>
/// <param name="Server">This is a dedicated server (the reason <paramref name="HudAvailable"/> is false there).</param>
/// <param name="OverlayWhy">Why the overlay does not draw, when it is the reason; else empty.</param>
/// <param name="InWorld">A world is played.</param>
/// <param name="Screen">The game's screen now.</param>
/// <param name="PartsAvailable">The game's parts can be read and moved.</param>
/// <param name="PartsWhy">Why not, in the game part's words.</param>
/// <param name="ScaleAvailable">The game's parts can be scaled.</param>
/// <param name="EditorOpen">An arrangement lease is held (by anyone).</param>
/// <param name="EditorIsKiln">... and it is Kiln's own (the arrange mode is open, or the bar editor has unsaved changes).</param>
/// <param name="BarsDraft">The page's bar editor has unsaved changes (it holds Kiln's lease).</param>
internal readonly record struct HudInputs(bool HudAvailable, bool Server, string OverlayWhy, bool InWorld, ScreenKind Screen,
    bool PartsAvailable, string PartsWhy, bool ScaleAvailable, bool EditorOpen, bool EditorIsKiln, bool BarsDraft = false);

/// <summary>What the page can do now and what it says.</summary>
/// <param name="CanEdit">Hide, show and reset take effect now (a short lease of its own).</param>
/// <param name="CanArrange">"Arrange on screen" works from where the player is.</param>
/// <param name="Notes">What to say, most important first.</param>
internal sealed record HudAvailability(bool CanEdit, bool CanArrange, IReadOnlyList<HudNote> Notes)
{
    /// <summary>Why the main action is off, or <see cref="HudReason.None"/>.</summary>
    public HudReason ArrangeBlocked => CanArrange ? HudReason.None : Notes.Count > 0 ? Notes[0].Reason : HudReason.None;
}

/// <summary>The page's rules.</summary>
internal static class PageHudModel
{
    /// <summary>What is available given <paramref name="i"/>. A blocked overlay, a server and no world block everything; another
    /// editor's lease blocks the page's own edits and the arrange mode; the pause menu or another game screen blocks only the
    /// arrange mode (the page's edits need no screen); missing game parts and scaling only say less is there.</summary>
    public static HudAvailability Assess(HudInputs i)
    {
        var notes = new List<HudNote>();
        if (!i.HudAvailable)
        {
            notes.Add(new HudNote(i.Server ? HudReason.Server : HudReason.OverlayOff, UiTone.Warn, i.Server ? "" : i.OverlayWhy));
            return new HudAvailability(false, false, notes);
        }
        if (!i.InWorld)
        {
            notes.Add(new HudNote(HudReason.NoWorld, UiTone.Info));
            return new HudAvailability(false, false, notes);
        }
        if (i.EditorOpen && !i.EditorIsKiln)
        {
            notes.Add(new HudNote(HudReason.EditorBusy, UiTone.Warn));
            AddParts(notes, i);
            return new HudAvailability(false, false, notes);
        }
        if (i.EditorOpen && i.EditorIsKiln && i.BarsDraft)
        {
            notes.Add(new HudNote(HudReason.BarsPending, UiTone.Info));
            AddParts(notes, i);
            return new HudAvailability(false, false, notes);
        }
        var canArrange = i.Screen == ScreenKind.InGame;
        if (!canArrange)
            notes.Add(new HudNote(i.Screen == ScreenKind.PauseMenu ? HudReason.PausedMenu : HudReason.OtherScreen, UiTone.Info));
        AddParts(notes, i);
        return new HudAvailability(!i.EditorOpen, canArrange && !i.EditorOpen, notes);
    }

    /// <summary>The bar editor's controls work: the HUD can be arranged here, and no other editor has it (the bar editor's own
    /// unsaved changes hold the lease, and that is not another editor).</summary>
    public static bool CanEditBars(HudInputs i, HudAvailability a) =>
        i.HudAvailable && i.InWorld && (a.CanEdit || (i.EditorOpen && i.EditorIsKiln && i.BarsDraft));

    private static void AddParts(List<HudNote> notes, HudInputs i)
    {
        if (!i.PartsAvailable) notes.Add(new HudNote(HudReason.PartsUnavailable, UiTone.Warn, i.PartsWhy));
        else if (!i.ScaleAvailable) notes.Add(new HudNote(HudReason.ScaleUnavailable, UiTone.Info));
    }

    /// <summary>The page's counts: the entries, the ones the player changed, the ones with a rectangle to pick on screen.</summary>
    public static (int Total, int Edited, int OnScreen) Counts(IEnumerable<HudEntry> entries)
    {
        int total = 0, edited = 0, onScreen = 0;
        foreach (var e in entries)
        {
            total++;
            if (HudEntries.Edited(e)) edited++;
            if (e.HasRect) onScreen++;
        }
        return (total, edited, onScreen);
    }

    /// <summary>Hide or show: the entry's hidden flag the other way. False for an entry the page cannot edit (not registered yet).</summary>
    public static bool CanToggle(HudEntry e, HudAvailability a) => a.CanEdit && e.Editable;

    /// <summary>Reset: the entry differs from its defaults and can be edited.</summary>
    public static bool CanReset(HudEntry e, HudAvailability a) => a.CanEdit && e.Editable && HudEntries.Edited(e);

    /// <summary>Reset all: anything differs from the defaults.</summary>
    public static bool CanResetAll(IEnumerable<HudEntry> entries, HudAvailability a) => a.CanEdit && entries.Any(e => e.Editable && HudEntries.Edited(e));

    /// <summary>The page's own edit of one entry through a short lease; <see cref="HudEditResult.Busy"/> says another HUD editor
    /// is open (the page then says so, whatever was clicked).</summary>
    public static HudEditResult ToggleHidden(HudEntry e, Func<IHudLease?> begin) =>
        HudQuickEdit.Run(begin, l => l.SetHidden(e, !e.Layout.Hidden));

    /// <summary>Reset of one entry through a short lease.</summary>
    public static HudEditResult Reset(HudEntry e, Func<IHudLease?> begin) => HudQuickEdit.Run(begin, l => l.Reset(e));

    /// <summary>Reset of every entry through a short lease.</summary>
    public static HudEditResult ResetAll(Func<IHudLease?> begin) => HudQuickEdit.Run(begin, l => l.ResetAll());
}
