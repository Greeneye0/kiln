// SPDX-License-Identifier: MIT
// The Installed Mods sort (#309) for the Settings directory's mods and the Keys page's groups (#350): the same choices
// (ModsSort) and rules (ModsRules.Order), by the mod that owns each row in the catalog. Render thread.
namespace Kiln;

/// <summary>A page's sort selector and the order it gives a list of rows. Each page has its own, for the session; it changes
/// what the page shows only. A row's facts are its owner's: a Kiln mod's or an EMF mod's catalog row (by its id), its place in
/// the catalog's order, its authors (the manifests, read on a worker: <see cref="PageMods.About"/>) and the day the launcher
/// imported it. A row whose owner the catalog does not list has none of them: after the known ones in load order, last by
/// author or by date.</summary>
internal sealed class ModListSort(ModsSort initial)
{
    /// <summary>The selector's words, in <see cref="ModsSort"/>'s order (the Installed Mods page's too).</summary>
    internal static string[] Labels() =>
        [KilnText.T("modspage.sort.load_order"), KilnText.T("modspage.sort.name_az"), KilnText.T("modspage.sort.name_za"),
            KilnText.T("modspage.sort.author_az"), KilnText.T("modspage.sort.author_za"), KilnText.T("modspage.sort.added_new"),
            KilnText.T("modspage.sort.added_old")];

    /// <summary>The room between the search and the selector, in UI units (the Installed Mods page's).</summary>
    internal const float Gap = PageMods.SelectGap;

    private int _generation = int.MinValue;
    private string[] _labels = [];
    private float _scale = 1, _widest;  // pixels per UI unit and the widest choice's words in pixels, as Width last found them
    private long _catalog = long.MinValue, _about = long.MinValue;
    private double _lastCheck = double.NegativeInfinity;
    private readonly Dictionary<string, (int Index, string Author, DateTimeOffset? Added)> _facts = new(StringComparer.Ordinal);
    // moves when the order may change (the choice, or what is known of the mods); the last order worked out, of rows with
    // these owners and titles: their indices in order
    private long _version;
    private (long Version, string?[] Owners, string[] Titles, int[] Order) _last = (-1, [], [], []);

    /// <summary>The choice.</summary>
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

    /// <summary>The selector's width in pixels at <paramref name="scale"/> pixels per unit: its longest choice whole, as the
    /// Installed Mods page sizes its selector, never more than about half of <paramref name="available"/> (the search's
    /// line).</summary>
    internal float Width(UiDraw ui, float scale, float available)
    {
        Words();
        (_scale, _widest) = (scale, 0);
        foreach (var label in _labels) _widest = Math.Max(_widest, ui.MeasureStyledText(label, GameTextStyle.UiControl).Width);
        return Math.Min(Math.Max(PageMods.SelectMinW * scale, _widest + PageMods.SelectChrome * scale), available * 0.48f);
    }

    /// <summary>Draws the selector in its place and keeps the facts its order needs: a mod's place and import day from the
    /// catalog (the cached snapshot, never a file read), its authors from the manifests when the order is by author. True when
    /// the order may have changed: the player chose, or what is known of the mods changed.</summary>
    internal bool Draw(UiDraw ui, ShellPageContext ctx, string id, string focus, float left, float top, float right, float bottom)
    {
        Words();
        var index = (int)Mode;
        if (ctx.WantsFocus(focus)) ui.FocusKeyboardHere();
        ui.PlaceNextWidget(left, top, right, bottom);
        // the choices' words are smaller where the selector may not be as wide as they are (Width), not cut: one size for all of
        // them, by the longest, so the open list, as wide as the selector, shows each one whole too
        var t = KilnShell.TokensNow;
        var size = TextFit.SizeFor(_widest, right - left - PageMods.SelectChrome * _scale, t.TypeOf(GameTextStyle.UiControl).Size, 14);
        using (ui.TokenOverride(UiKit.Sized(t, GameTextStyle.UiControl, size)))
            ui.Dropdown(id, ref index, _labels);
        var st = ui.LastWidget;
        Open = st.Active;
        if (st.Focused) ctx.Focused(focus);
        if (st.Active) ctx.HoldKeys();
        var changed = Choose((ModsSort)index);
        if (Mode is ModsSort.NameAz or ModsSort.NameZa) return changed;

        var snap = ModCatalog.Snapshot(TimeSpan.FromSeconds(2));
        var authors = Mode is ModsSort.AuthorAz or ModsSort.AuthorZa;
        // the manifests as the Installed Mods page asks for them: a new mod's at once, those that changed every two seconds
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

    /// <summary>The facts of the catalog's Kiln and EMF mods (<paramref name="mods"/> in the catalog's order), by id.</summary>
    internal void Update(IReadOnlyList<CatalogMod> mods, Func<CatalogMod, string> author)
    {
        _facts.Clear();
        for (int i = 0; i < mods.Count; i++)
        {
            var m = mods[i];
            foreach (var part in m.Parts())  // a pair's settings are listed by their own id, at the pair's place
                if (part.Engine is "kiln" or "emf")
                    _facts.TryAdd(part.Id, (i, author(m), m.Imported));
        }
        _version++;
    }

    /// <summary><paramref name="rows"/> in the chosen order, by <paramref name="title"/> (the name the page shows) and the facts
    /// of <paramref name="owner"/> (a mod's id), with the rules of the Installed Mods page; rows equal in the order go by their
    /// owner's id, and in load order (where a mod's rows share a place) as they came. The order is worked out again only when
    /// the rows' owners or titles, the choice or the facts changed: a list built anew each frame with the same rows (new
    /// instances of the same owners) takes the last order. <paramref name="into"/>: a list to fill and answer (the caller's,
    /// reused each frame) instead of a new array.</summary>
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
