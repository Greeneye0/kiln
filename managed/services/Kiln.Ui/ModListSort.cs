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

    /// <summary>The room between the search and the selector, in UI units (the Installed Mods page's).</summary>
    internal const float Gap = PageMods.SelectGap;

    private int _generation = int.MinValue;
    private string[] _labels = [];
    private long _catalog = long.MinValue, _about = long.MinValue;
    private double _lastCheck = double.NegativeInfinity;
    private readonly Dictionary<string, (int Index, string Author, DateTimeOffset? Added)> _facts = new(StringComparer.Ordinal);
    // moves when the order may change (the choice, or what is known of the mods); the last order worked out, of rows with
    // these owners and titles: their indices in order
    private long _version;
    private (long Version, string?[] Owners, string[] Titles, int[] Order) _last = (-1, [], [], []);
    internal ModsSort Mode { get; private set; } = Enum.IsDefined(initial) ? initial : ModsSort.LoadOrder;

    /// <summary>The selector's list is open this frame (it has the keyboard and the controller's buttons).</summary>
    internal bool Open { get; private set; }

    /// <summary>Chooses <paramref name="mode"/>; true when the choice changed.</summary>
    internal bool Choose(ModsSort mode)
    {
        if (mode == Mode || !Enum.IsDefined(mode)) return false;
        Mode = mode;
        _version++;
        return true;
    }

    private void Words()
    {
        if (_generation == KilnText.Generation) return;
        _labels = Labels();
        _generation = KilnText.Generation;
    }

    internal float Width(UiDraw ui, float scale, float available)
    {
        Words();
        var width = PageMods.SelectMinW * scale;
        foreach (var label in _labels)
            width = Math.Max(width, ui.MeasureStyledText(label, GameTextStyle.UiControl).Width + PageMods.SelectChrome * scale);
        return Math.Min(width, available * 0.48f);
    }

    // True when the order or the underlying metadata changed. Only a choice by the player resets scroll.
    internal bool Draw(UiDraw ui, ShellPageContext ctx, string id, string focus, float left, float top, float right, float bottom)
    {
        Words();
        var index = (int)Mode;
        if (ctx.WantsFocus(focus)) ui.FocusKeyboardHere();
        ui.PlaceNextWidget(left, top, right, bottom);
        ui.Dropdown(id, ref index, _labels);
        var st = ui.LastWidget;
        Open = st.Active;
        if (st.Focused) ctx.Focused(focus);
        if (st.Active) ctx.HoldKeys();
        var changed = Choose((ModsSort)index);
        if (Mode is ModsSort.NameAz or ModsSort.NameZa) return changed;

        var snap = ModCatalog.Snapshot(TimeSpan.FromSeconds(2));
        var authors = Mode is ModsSort.AuthorAz or ModsSort.AuthorZa;
        if (authors && (changed || snap.Version != _catalog)) PageMods.About.Want(snap.Mods);
        if (authors && ctx.NowMs - _lastCheck is < 0 or >= 2000)
        {
            _lastCheck = ctx.NowMs;
            PageMods.About.Refresh();
        }
        var about = authors ? PageMods.About.Stamp : -1;
        if (_catalog == snap.Version && _about == about) return changed;
        _catalog = snap.Version;
        _about = about;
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
        _version++;
    }

    // The order is worked out again only when the rows' owners or titles, the choice or the facts changed: a list built anew
    // each frame with the same rows (new instances of the same owners) takes the last order. `into`: a list to fill and
    // answer (the caller's, reused each frame) instead of a new array.
    internal IReadOnlyList<T> Sort<T>(IReadOnlyList<T> rows, Func<T, string> title, Func<T, string?> owner, List<T>? into = null)
    {
        if (rows.Count < 2) return rows;
        if (!SameRows(rows, title, owner))
        {
            var n = rows.Count;
            var owners = new string?[n];
            var titles = new string[n];
            var facts = new (int Index, string Author, DateTimeOffset? Added)[n];
            for (var i = 0; i < n; i++)
            {
                owners[i] = owner(rows[i]);
                titles[i] = title(rows[i]);
                facts[i] = owners[i] is { } id && _facts.TryGetValue(id, out var f) ? f : (int.MaxValue, "", null);
            }
            var all = Enumerable.Range(0, n);
            var order = ModsRules.Order(all, Mode, i => titles[i], i => facts[i].Author, i => facts[i].Added)?.ThenBy(i => owners[i], StringComparer.Ordinal)
                ?? all.OrderBy(i => facts[i].Index);
            _last = (_version, owners, titles, order.ToArray());
        }
        var at = _last.Order;
        if (into is null)
        {
            var sorted = new T[at.Length];
            for (var i = 0; i < at.Length; i++) sorted[i] = rows[at[i]];
            return sorted;
        }
        into.Clear();
        foreach (var i in at) into.Add(rows[i]);
        return into;
    }

    // the rows the last order was worked out for, at this version
    private bool SameRows<T>(IReadOnlyList<T> rows, Func<T, string> title, Func<T, string?> owner)
    {
        if (_last.Version != _version || _last.Order.Length != rows.Count) return false;
        for (var i = 0; i < rows.Count; i++)
            if (!string.Equals(owner(rows[i]), _last.Owners[i], StringComparison.Ordinal) ||
                !string.Equals(title(rows[i]), _last.Titles[i], StringComparison.Ordinal))
                return false;
        return true;
    }
}
