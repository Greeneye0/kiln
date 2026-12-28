// SPDX-License-Identifier: MIT
// Named UI layouts at work: takes the present arrangement (Capture), puts another one in place at once (Use) and takes that back
// (Undo). The HUD page (PageHud.Layouts.cs) and mods (Ui.Layouts) both go through here. A game whose player has no layout and
// no mod that asks never comes here: no file is read, nothing is copied, no frame is watched.
namespace Kiln;

internal static class UiLayouts
{
    private static readonly object Changing = new();

    /// <summary>What mods added to <see cref="Ui.Layouts.Applied"/>.</summary>
    internal static readonly OwnedList<Action<UiLayoutInfo?>> Applied = new("Ui.Layouts.Applied");

    /// <summary>Whether a mod is in this game (tests give their own).</summary>
    internal static Func<string, bool> IsHere = static mod =>
        Mods.IsLoaded(mod) || HudPanels.HasPanelOf(mod) || Array.Exists(UiEngine.Windows, w => w.OwnerId == mod);

    /// <summary>The arrangement as it is saved now: the remembered windows and screens, the HUD's pieces and the bars. A window
    /// the player never moved is not in it; a HUD piece that is where it belongs is, so the layout puts it back there.</summary>
    public static UiLayoutData Capture(string name)
    {
        HudLayouts.Load();
        var windows = new Dictionary<(string Mod, bool Window, string Id), UiPlacements.Entry?>();
        foreach (var (key, entry) in UiPlacements.All())
            if (HudLayouts.ValidId(key.Mod) && HudLayouts.ValidId(key.Id)) windows[key] = entry with { AlsoKilns = false };
        return HudPanels.Capture(name) with { Windows = windows };
    }

    /// <summary>Saves the present arrangement under a name (over the layout with that name); null for a name with nothing in it.</summary>
    public static UiLayoutData? Save(string? name)
    {
        if (UiLayoutData.CleanName(name) is not { } clean) return null;
        var layout = Capture(clean);
        UiLayoutStore.Put(layout);
        return layout;
    }

    /// <summary>A name no layout has yet ("Layout 2"), for the name field.</summary>
    public static string FreeName()
    {
        for (var i = 1; ; i++)
        {
            var name = UiLayoutData.CleanName(KilnText.T("hudlayouts.default_name", ("n", i))) ?? $"Layout {i}";
            // a translation without the number would never end
            if (UiLayoutStore.Find(name) is null || i > 1000) return name;
        }
    }

    public static UiLayoutResult Use(string? name)
    {
        if (!Hud.Available) return UiLayoutResult.Unavailable;
        if (UiLayoutStore.Find(name) is not { } layout) return UiLayoutResult.NotFound;
        UiLayoutResult r;
        lock (Changing)
        {
            r = Apply(layout, out var before);
            // the same layout twice: what was there before the first time stays the way back
            if (r == UiLayoutResult.Done) UiLayoutUndo.Set(layout.Name, Changes(before!) ? before : UiLayoutUndo.Get().Before);
        }
        if (r == UiLayoutResult.Done) Tell(Info(layout));
        return r;
    }

    public static bool CanUndo => Hud.Available && UiLayoutUndo.Get().Before is not null;

    /// <summary>Puts back what was there before the last <see cref="Use"/>, for everything that layout named. One step.</summary>
    public static UiLayoutResult Undo()
    {
        if (!Hud.Available) return UiLayoutResult.Unavailable;
        UiLayoutResult r;
        lock (Changing)
        {
            if (UiLayoutUndo.Get().Before is not { } before) return UiLayoutResult.NotFound;
            r = Apply(before, out _);
            if (r == UiLayoutResult.Done) UiLayoutUndo.Set(null, null);
        }
        if (r == UiLayoutResult.Done) Tell(null);
        return r;
    }

    private static UiLayoutResult Apply(UiLayoutData layout, out UiLayoutData? before)
    {
        HudLayouts.Load();
        layout = layout.For(HudPanels.LayoutWidth());
        switch (HudPanels.UseLayout(layout, out before))
        {
            case HudPanels.LayoutUse.EditorOpen: return UiLayoutResult.EditorOpen;
            case HudPanels.LayoutUse.NoProfile: return UiLayoutResult.Unavailable;
        }
        before = before! with { Windows = UiPlacements.Apply(layout.Windows) };
        return UiLayoutResult.Done;
    }

    // whether going back to `before` would change anything now
    private static bool Changes(UiLayoutData before)
    {
        var (panels, bars) = HudLayouts.All();
        foreach (var (key, piece) in before.Pieces)
            if ((panels.TryGetValue(key, out var now) ? now : (HudPanelLayout?)null) != piece?.Layout) return true;
        if (before.Bars is { } b && b != BarsPlace.From(bars)) return true;
        var windows = UiPlacements.All();
        foreach (var (key, entry) in before.Windows)
            if ((windows.TryGetValue(key, out var now) ? now : (UiPlacements.Entry?)null) != entry) return true;
        return false;
    }

    private static void Tell(UiLayoutInfo? layout)
    {
        foreach (var (fn, mod) in Applied.Snapshot()) UiModCalls.Invoke(mod, fn, layout, "Ui.Layouts.Applied");
    }

    /// <summary>Renames a layout, and the name this profile remembers with it.</summary>
    public static UiLayoutResult Rename(string? from, string? to)
    {
        if (UiLayoutStore.Find(from) is not { } layout) return UiLayoutResult.NotFound;
        if (UiLayoutData.CleanName(to) is not { } clean) return UiLayoutResult.BadName;
        if (!UiLayoutStore.Rename(layout.Name, clean)) return UiLayoutResult.NameTaken;
        var (used, before) = UiLayoutUndo.Get();
        if (used is not null && UiLayoutData.SameName(used, layout.Name)) UiLayoutUndo.Set(clean, before);
        return UiLayoutResult.Done;
    }

    /// <summary>The layout this profile used last, while it still exists.</summary>
    public static UiLayoutData? Used => UiLayoutStore.Find(UiLayoutUndo.Get().Used);

    // ---- in words ----

    public static UiLayoutInfo Info(UiLayoutData l)
    {
        var missing = l.Mods.Where(m => !IsHere(m)).ToArray();
        var gone = l.Windows.Count(w => w.Value is not null && missing.Contains(w.Key.Mod)) +
                   l.Pieces.Count(p => p.Value is not null && missing.Contains(p.Key.Mod));
        return new UiLayoutInfo(l.Name, l.Windows.Count(w => w.Value is not null), l.PieceCount, Hidden(l), missing, gone);
    }

    private static string[] Hidden(UiLayoutData l) =>
    [
        .. UiLayoutCode.Known.Where(k => l.Pieces.TryGetValue(k, out var p) && p is { Layout.Hidden: true }).Select(PieceName),
        .. BarColors.Bars.Where(b => l.Bars?.Of(b).Hidden == true).Select(PageHud.BarName),
        .. l.Pieces.Where(p => p.Value is { Layout.Hidden: true } && Array.IndexOf(UiLayoutCode.Known, p.Key) < 0).Select(p => PieceName(p.Key)).Order(StringComparer.CurrentCulture),
    ];

    /// <summary>A piece's name as the HUD page has it; one of a mod that is not here by its id in words.</summary>
    internal static string PieceName(HudPanelKey key)
    {
        for (var i = 0; i < HudPanels.LineBoxKeys.Count; i++)
            if (HudPanels.LineBoxKeys[i] == key) return KilnText.T("hudpage.line_box", ("where", HudNames.Anchor((HudAnchor)i)));
        if (HudPanels.PartOf(key) is { } part) return HudNames.Part(part);
        return HudPanels.TitleOf(key) is { Length: > 0 } title ? title : SettingsText.Humanize(key.Id);
    }

    /// <summary>One sentence on why a text is no layout.</summary>
    internal static string Words(UiLayoutCodeProblem problem) => problem switch
    {
        UiLayoutCodeProblem.NoCode => KilnText.T("hudlayouts.code.none"),
        UiLayoutCodeProblem.Newer => KilnText.T("hudlayouts.code.newer"),
        UiLayoutCodeProblem.TooLarge => KilnText.T("hudlayouts.code.large"),
        UiLayoutCodeProblem.Damaged => KilnText.T("hudlayouts.code.damaged"),
        _ => "",
    };

    internal static void Flush()
    {
        UiLayoutStore.Flush();
        UiLayoutUndo.Flush();
    }

    internal static void ResetForTests()
    {
        UiLayoutStore.ResetForTests();
        UiLayoutUndo.ResetForTests();
        IsHere = static mod => Mods.IsLoaded(mod) || HudPanels.HasPanelOf(mod) || Array.Exists(UiEngine.Windows, w => w.OwnerId == mod);
    }
}
