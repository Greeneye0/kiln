// SPDX-License-Identifier: MIT
#pragma warning disable KILNX033
namespace Kiln;

// Session-local display order. Only the mod portion of a directory is passed here.
internal sealed class ModListSort(ModsSort initial)
{
    internal static string[] Labels() =>
        [KilnText.T("modspage.sort.load_order"), KilnText.T("modspage.sort.name_az"), KilnText.T("modspage.sort.name_za"),
            KilnText.T("modspage.sort.author_az"), KilnText.T("modspage.sort.author_za"), KilnText.T("modspage.sort.added_new"),
            KilnText.T("modspage.sort.added_old")];  // ModsSort's order

    private int _generation = int.MinValue;
    private string[] _labels = [];
    private long _version = long.MinValue, _stamp = long.MinValue;
    private double _lastCheck = double.NegativeInfinity;
    private readonly Dictionary<string, (int Index, string Author, DateTimeOffset? Added)> _facts = new(StringComparer.Ordinal);
    internal ModsSort Mode { get; private set; } = initial;

    internal float Width(UiDraw ui, float scale, float available)
    {
        if (_generation != KilnText.Generation)
        {
            _labels = Labels();
            _generation = KilnText.Generation;
        }
        var width = 170 * scale;
        foreach (var label in _labels)
            width = Math.Max(width, ui.MeasureStyledText(label, GameTextStyle.UiControl).Width + 52 * scale);
        return Math.Min(width, available * 0.48f);
    }

    // True when the order or the underlying metadata changed. Only a choice by the player resets scroll.
    internal bool Draw(UiDraw ui, ShellPageContext ctx, string id, string focus, float left, float top, float right, float bottom)
    {
        var index = (int)Mode;
        if (ctx.WantsFocus(focus)) ui.FocusKeyboardHere();
        ui.PlaceNextWidget(left, top, right, bottom);
        ui.Dropdown(id, ref index, _labels);
        if (ui.LastWidget.Focused) ctx.Focused(focus);
        if (ui.LastWidget.Active) ctx.HoldKeys();
        var changed = Mode != (ModsSort)index;
        Mode = (ModsSort)index;
        if (Mode is ModsSort.NameAz or ModsSort.NameZa) return changed;

        var snap = ModCatalog.Snapshot(TimeSpan.FromSeconds(2));
        var authors = Mode is ModsSort.AuthorAz or ModsSort.AuthorZa;
        if (authors && (changed || snap.Version != _version)) PageMods.About.Want(snap.Mods);
        if (authors && ctx.NowMs - _lastCheck is < 0 or >= 2000)
        {
            _lastCheck = ctx.NowMs;
            PageMods.About.Refresh();
        }
        var stamp = authors ? PageMods.About.Stamp : -1;
        if (_version == snap.Version && _stamp == stamp) return changed;
        _version = snap.Version;
        _stamp = stamp;
        Update(snap.Mods, m => authors ? PageMods.About.Get(m)?.Authors ?? "" : "");
        return true;
    }

    internal void Update(IReadOnlyList<CatalogMod> mods, Func<CatalogMod, string> author)
    {
        _facts.Clear();
        for (int i = 0; i < mods.Count; i++)
        {
            var m = mods[i];
            if (m.Engine is "kiln" or "emf")
                _facts.TryAdd(m.Id, (i, author(m), m.Imported));
        }
    }

    internal IReadOnlyList<T> Sort<T>(IReadOnlyList<T> rows, Func<T, string> title, Func<T, string?> owner)
    {
        if (rows.Count < 2) return rows;
        (int Index, string Author, DateTimeOffset? Added) Facts(T row) =>
            owner(row) is { } id && _facts.TryGetValue(id, out var f) ? f : (int.MaxValue, "", null);
        var ordered = ModsRules.Order(rows, Mode, title, r => Facts(r).Author, r => Facts(r).Added)
            ?? rows.OrderBy(r => Facts(r).Index);
        return Mode == ModsSort.LoadOrder ? ordered.ToArray() : ordered.ThenBy(owner, StringComparer.Ordinal).ToArray();
    }
}
