// SPDX-License-Identifier: MIT
// The Settings page's form: a setting that others need ([ShowWhen]) has a small arrow before its name, and those others are
// drawn right under it, indented. The arrow says what shows under it now (down: something, right: nothing) and follows the
// values by itself. The pointer can put away what the picked option uses and get it back, never open what it does not use.
// Only what is drawn: SettingsOwner.Fields keep the config's order.
namespace Kiln;

internal sealed partial class PageSettings
{
    // the column the arrows stand in, and how far a setting is in from the one it needs, in units: a section's arrow stands in
    // the same column, its words begin where the names do
    internal const float ArrowColumn = 18, TreeIndent = 18;

    // the indents a row can have: from the third level on they stay the same
    private const int TreeLevels = 2;

    /// <summary>A setting in the order the form draws. <paramref name="Parent"/>: the index of the one it is under (-1: none).
    /// <paramref name="Stays"/>: greyed out rather than left out while it is not used, so no arrow puts it away.</summary>
    private readonly record struct TreeNode(SettingField Field, int Parent, bool Stays, bool Controls);

    // what a frame makes of a node: whether it is drawn and at which indent, what the player chose for its arrow (null: nothing),
    // whether an arrow over it puts away what is under it; then of the rows under it: one is drawn, one that an arrow can put
    // away is drawn, one is not drawn, one would be drawn without the player's choice
    private struct TreeState
    {
        public bool Drawn, Forced, Away, Below, Closable, Openable, Applies;
        public bool? Open;
        public int Depth;
    }

    /// <summary>A drawn row's place: its indent and its arrow (null: none; true: down). A click on it puts away what is under it
    /// (<paramref name="Closes"/>) or gets it back (<paramref name="Opens"/>); neither: it always shows, or is not used now.
    /// <paramref name="Applies"/>: by the values something under it shows.</summary>
    private readonly record struct RowPlace(int Depth, bool? Arrow, bool Closes, bool Opens, bool Applies);

    private (IReadOnlyList<SettingField>? Fields, IReadOnlyList<SettingField>? Shown, TreeNode[] Nodes, bool Any) _tree = (null, null, [], false);
    private TreeState[] _states = [];
    private readonly List<RowPlace> _places = [];
    private readonly List<int> _path = [];

    // the arrows the player turned, by owner and setting, with that setting's value then: once it has another one the arrow is
    // by itself again. Kept as long as the sections' choices.
    private readonly Dictionary<(string Owner, string Key), (bool Open, object? Value)> _arrows = [];
    private bool _arrowTurned;  // by the last frame's click: the scroll stays, whatever row has the focus

    /// <summary>Tests: the rows the form last laid out, with their indents, their arrows (null: none; true: down) and whether a
    /// click turns those.</summary>
    internal IReadOnlyList<(string Key, int Depth, bool? Arrow, bool Turns)> Rows =>
        _visible.Select((f, i) => (f.Key, _places[i].Depth, _places[i].Arrow, _places[i].Closes || _places[i].Opens)).ToArray();

    /// <summary>Tests: a frame's list of the rows of <paramref name="owner"/>, without drawing.</summary>
    internal IReadOnlyList<SettingField> VisibleForTests(SettingsOwner owner, ShellPageContext ctx) => Visible(owner, owner.Fields, "", ctx);

    private void ReleaseTree()
    {
        _tree = (null, null, [], false);
        Array.Clear(_states);
        _places.Clear();
        _arrowTurned = false;
    }

    /// <summary>The settings to draw of those the term leaves, in the order they are drawn: greyed out, or left out (never while
    /// a term is set: the search finds them). The same list as the frame before while nothing changed; <see cref="_places"/>
    /// has each one's place.</summary>
    private IReadOnlyList<SettingField> Visible(SettingsOwner owner, IReadOnlyList<SettingField> shown, string term, ShellPageContext ctx)
    {
        MapFields(owner);
        _hiddenBy.Clear();
        _places.Clear();
        if (_fieldMap.ByPath is null)
        {
            if (_tree.Any) ReleaseTree();
            return shown;
        }
        var nodes = Tree(owner, shown);
        var searching = term.Length > 0;
        if (!searching && _tree.Any && ctx.Nav.IsOpen)
        {
            ShowRow(owner, nodes, _reveal);
            ShowRow(owner, nodes, _openFor);
            if (ctx.Nav.FocusWanted is { } wanted && wanted.StartsWith("field:", StringComparison.Ordinal)) ShowRow(owner, nodes, wanted[6..]);
        }
        if (_states.Length < nodes.Length) _states = new TreeState[nodes.Length];
        _drawn.Clear();
        for (var i = 0; i < nodes.Length; i++)
        {
            var (f, parent, stays, controls) = nodes[i];
            var row = Dressed(owner, f, out var hide);
            var s = new TreeState { Open = controls && !searching ? ArrowOf(owner.Id, f) : null };
            if (searching) s.Drawn = true;
            else if (parent < 0) s.Drawn = !hide;
            else
            {
                ref var over = ref _states[parent];
                s.Forced = f.Error is not null || f.RestartPending || stays && !hide;
                s.Drawn = s.Forced || over.Drawn && (over.Open ?? (!hide && !over.Away));
                if (!hide && !s.Forced && !(nodes[parent].Parent is var up and >= 0 && _states[up].Away)) over.Applies = true;
            }
            s.Away = s.Open is { } open ? !open : parent >= 0 && _states[parent].Away;
            if (s.Drawn)
            {
                for (var p = parent; p >= 0; p = nodes[p].Parent)
                    if (_states[p].Drawn)
                    {
                        s.Depth = Math.Min(TreeLevels, _states[p].Depth + 1);
                        break;
                    }
                _hiddenBy.Remove(f.Key);
                _drawn.Add(row);
            }
            else if (parent >= 0) _hiddenBy.TryAdd(f.Key, nodes[parent].Field.Key);
            _states[i] = s;
        }
        for (var i = nodes.Length - 1; i >= 0; i--)
        {
            if (nodes[i].Parent is var parent && parent < 0) continue;
            ref var s = ref _states[i];
            ref var over = ref _states[parent];
            over.Below |= s.Drawn || s.Below;
            over.Closable |= s.Drawn && !s.Forced;
            over.Openable |= !s.Drawn;
        }
        for (var i = 0; i < nodes.Length; i++)
            if (_states[i] is { Drawn: true } s)
                _places.Add(new RowPlace(s.Depth, nodes[i].Controls && !searching ? s.Below : null, s.Closable, s.Openable && s.Applies, s.Applies));
        var same = _visible.Count == _drawn.Count;
        for (var i = 0; same && i < _drawn.Count; i++) same = ReferenceEquals(_visible[i], _drawn[i]);
        return same ? _visible : _visible = _drawn.ToArray();
    }

    // The settings in the order they are drawn, each right after the one its own [ShowWhen] names (a section's condition moves
    // nothing) and what is under that one already. One whose setting is not on the page stays where it is. Made again when the
    // owner is read again or the term changed.
    private TreeNode[] Tree(SettingsOwner owner, IReadOnlyList<SettingField> shown)
    {
        var fields = owner.Fields;
        if (ReferenceEquals(_tree.Fields, fields) && ReferenceEquals(_tree.Shown, shown)) return _tree.Nodes;
        var n = fields.Count;
        int[] parent = new int[n], firstUnder = new int[n], next = new int[n], at = new int[n];
        var stays = new bool[n];
        var index = new Dictionary<string, int>(n, StringComparer.Ordinal);
        for (var i = 0; i < n; i++) index[fields[i].Key] = i;
        var any = false;
        for (var i = 0; i < n; i++)
        {
            parent[i] = firstUnder[i] = next[i] = -1;
            if (fields[i].Needs is not { } needs || needs.File.OwnCondition(needs.Path) is not { } own) continue;
            stays[i] = own.Greyed;
            if (_fieldMap.ByPath!.TryGetValue((needs.File.Id, own.Path), out var by) && by.SectionId == fields[i].SectionId)
                parent[i] = index[by.Key];
        }
        for (var i = n - 1; i >= 0; i--)
        {
            var steps = 0;
            for (var p = parent[i]; p >= 0 && steps <= n; p = parent[p]) steps++;
            if (steps > n) parent[i] = -1;  // a circle (Kiln.Api leaves none): it opens here
            if (parent[i] is not (var over and >= 0)) continue;
            any = true;
            next[i] = firstUnder[over];
            firstUnder[over] = i;
        }
        HashSet<string>? left = null;
        if (!ReferenceEquals(shown, fields)) left = shown.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var nodes = new List<TreeNode>(shown.Count);
        for (var root = 0; root < n; root++)
        {
            if (parent[root] >= 0) continue;
            for (var i = root; ;)
            {
                var over = parent[i] < 0 ? -1 : at[parent[i]];
                at[i] = over;  // a row the term leaves out: what is under it goes under the next one over it
                if (left is null || left.Contains(fields[i].Key))
                {
                    at[i] = nodes.Count;
                    nodes.Add(new TreeNode(fields[i], over, stays[i], firstUnder[i] >= 0));
                }
                if (firstUnder[i] >= 0)
                {
                    i = firstUnder[i];
                    continue;
                }
                while (i != root && next[i] < 0) i = parent[i];
                if (i == root) break;
                i = next[i];
            }
        }
        _tree = (fields, shown, nodes.ToArray(), any);
        return _tree.Nodes;
    }

    private bool? ArrowOf(string ownerId, SettingField f)
    {
        if (_arrows.Count == 0 || !_arrows.TryGetValue((ownerId, f.Key), out var turned)) return null;
        if (Equals(turned.Value, _editor.Shown(ownerId, f))) return turned.Open;
        _arrows.Remove((ownerId, f.Key));
        return null;
    }

    // a jump to a setting (a focus target, the match the player went to, the setting a form is opened on) opens the arrows over
    // it, the only thing that shows a setting that is not used under one
    private void ShowRow(SettingsOwner owner, TreeNode[] nodes, string? key)
    {
        if (key is null) return;
        var at = 0;
        while (at < nodes.Length && nodes[at].Field.Key != key) at++;
        if (at == nodes.Length) return;
        _path.Clear();
        for (var i = at; i >= 0; i = nodes[i].Parent) _path.Add(i);
        for (var k = _path.Count - 1; k > 0; k--)
        {
            var over = nodes[_path[k]].Field;
            Dressed(owner, over, out var gone);
            if (gone && k == _path.Count - 1) return;  // its whole section is left out
            var under = nodes[_path[k - 1]];
            Dressed(owner, under.Field, out var hide);
            if (hide) _arrows[(owner.Id, over.Key)] = (true, _editor.Shown(owner.Id, over));
            else if (!under.Stays && ArrowOf(owner.Id, over) == false) _arrows.Remove((owner.Id, over.Key));
        }
    }

    // The arrow in the column before a row's name (nameX), the middle of the name's line at cy, the row from y on and h tall. It
    // is for the pointer only: the keys and the controller pick the option, which opens it.
    private void ArrowDraw(UiDraw ui, ShellPageContext ctx, UiTokens t, SettingsOwner owner, SettingField f, RowPlace place, float nameX, float cy,
        float y, float h)
    {
        if (place.Arrow is not { } down) return;
        var s = ctx.Scale;
        var left = nameX - ArrowColumn * s;
        var hot = false;
        if (place.Closes || place.Opens)
        {
            SettingsDraw.MoveTo(ui, left - 4 * s, y);
            ui.Space(ArrowColumn * s, h);  // an item without an id: never a focus stop
            hot = ui.ItemHovered;
            if (ctx.Nav.IsOpen && ui.ItemClicked()) TurnArrow(ctx, owner, f, place);
        }
        SettingsDraw.Arrow(ui, left + 5 * s, cy, 10 * s, down, t[hot ? UiToken.Ink : UiToken.CaptionGold]);
    }

    private void TurnArrow(ShellPageContext ctx, SettingsOwner owner, SettingField f, RowPlace place)
    {
        _editor.Flush(_target, ctx.NowMs);  // a value being typed under it applies, as when its box loses the focus
        if (place.Closes && place.Applies) _arrows[(owner.Id, f.Key)] = (false, _editor.Shown(owner.Id, f));
        else _arrows.Remove((owner.Id, f.Key));  // as it is by itself: open where the values use something under it
        _arrowTurned = true;
        UiGameLook.PlaySound(place.Closes ? UiSound.Close : UiSound.Open);
    }
}
